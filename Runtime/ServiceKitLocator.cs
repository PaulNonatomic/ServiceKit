using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

#if SERVICEKIT_UNITASK
using Cysharp.Threading.Tasks;
using ServiceWaiter = Cysharp.Threading.Tasks.UniTaskCompletionSource<object>;
#else
using System.Threading.Tasks;
using ServiceWaiter = System.Threading.Tasks.TaskCompletionSource<object>;
#endif

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// Result of an atomic service resolution check.
	/// </summary>
	public enum ServiceResolutionStatus
	{
		Ready,
		RegisteredNotReady,
		NotRegistered
	}

	/// <summary>
	/// The default <see cref="IServiceKitLocator"/> - a <see cref="ScriptableObject"/> asset that holds the
	/// registered services for a project or scene. Create one via <c>Assets &gt; Create &gt; ServiceKit &gt;
	/// ServiceKitLocator</c> and assign it to a <see cref="ServiceKitBehaviour"/>'s serialized field (or any
	/// <c>[SerializeField] ServiceKitLocator</c>). Multiple locators can coexist; each owns its own service
	/// registry and dependency graph.
	/// </summary>
	[CreateAssetMenu(fileName = "ServiceKit", menuName = "ServiceKit/ServiceKitLocator")]
	public class ServiceKitLocator : ScriptableObject, IServiceKitLocator, IServiceInstanceRegistry, IServiceOwnerRegistry
	{
		private const string DontDestroyOnLoadSceneName = "DontDestroyOnLoad";

		private readonly Dictionary<Type, ServiceInfo> _readyServices = new Dictionary<Type, ServiceInfo>();
		private readonly Dictionary<Type, RegisteredServiceInfo> _registeredServices = new Dictionary<Type, RegisteredServiceInfo>();

		// Owner MonoBehaviours this locator listens to, so the services they own go when they are destroyed.
		private readonly Dictionary<MonoBehaviour, CancellationTokenRegistration> _ownerSubscriptions = new Dictionary<MonoBehaviour, CancellationTokenRegistration>();

		// Callers waiting in GetServiceAsync, per type. Each caller has its own waiter, removed when its wait ends
		// for any reason, so a cancelled or timed-out wait leaves nothing behind.
		private readonly Dictionary<Type, List<ServiceWaiter>> _serviceAwaiters = new Dictionary<Type, List<ServiceWaiter>>();

		private readonly object _lock = new object();
		private readonly HashSet<Scene> _trackedScenes = new HashSet<Scene>();

		// Per-locator dependency graph. Owned here so circular detection, exemptions and
		// circular-error state never leak between independent ServiceKitLocator instances.
		private readonly ServiceDependencyGraph _dependencyGraph = new ServiceDependencyGraph();
		internal ServiceDependencyGraph DependencyGraph => _dependencyGraph;

		private class RegisteredServiceInfo
		{
			public ServiceInfo ServiceInfo { get; set; }
#if UNITY_EDITOR
			public DateTime RegisteredAt { get; set; }
			public List<Type> WaitingForDependencies { get; set; } = new List<Type>();
#endif
		}

		public void RegisterService<T>(T service, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, false, null, registeredBy);
		}

		public void RegisterService<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, false, tags, registeredBy);
		}

		public void RegisterServiceWithCircularExemption<T>(T service, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, true, null, registeredBy);
		}

		public void RegisterServiceWithCircularExemption<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, true, tags, registeredBy);
		}

		// Non-generic registration methods
		public void RegisterService(Type serviceType, object service, [CallerMemberName] string registeredBy = null)
		{
			RegisterServiceInternal(serviceType, service, false, null, registeredBy);
		}

		public void RegisterService(Type serviceType, object service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null)
		{
			RegisterServiceInternal(serviceType, service, false, tags, registeredBy);
		}

		public void RegisterServiceWithCircularExemption(Type serviceType, object service, [CallerMemberName] string registeredBy = null)
		{
			RegisterServiceInternal(serviceType, service, true, null, registeredBy);
		}

		public void RegisterServiceWithCircularExemption(Type serviceType, object service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null)
		{
			RegisterServiceInternal(serviceType, service, true, tags, registeredBy);
		}

		private void RegisterService<T>(T service, bool exemptFromCircularDependencyCheck, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class
		{
			ValidateServiceNotNull<T>(service, registeredBy);
			RegisterServiceInternal(typeof(T), service, exemptFromCircularDependencyCheck, tags, registeredBy);
		}

		private void RegisterServiceInternal(Type serviceType, object service, bool exemptFromCircularDependencyCheck, ServiceTag[] tags, [CallerMemberName] string registeredBy = null)
		{
			ValidateServiceNotNull(serviceType, service, registeredBy);

			// A destroyed UnityEngine.Object passes the null check above (it is not reference-null) but is
			// unusable; warn so the bug is visible at registration instead of surfacing later as a null
			// dependency. Governed by the ServiceKitSettings.WarnOnDestroyedRegistration toggle (default on).
			if (ServiceKitSettings.Instance.WarnOnDestroyedRegistration && service is UnityEngine.Object destroyedObject && destroyedObject == null)
			{
				Debug.LogWarning($"[ServiceKit] Registering '{serviceType.Name}'" +
					(registeredBy != null ? $" by '{registeredBy}'" : string.Empty) +
					" from a destroyed object; it is registered but will not be usable.");
			}

			lock (_lock)
			{
				// A type has one provider at a time. Resolve any existing holder before touching state.
				if (TryGetHolder(serviceType, out var existingService, out var existingIsReady))
				{
					if (ReferenceEquals(existingService, service))
					{
						// Same instance again (e.g. a pooled object or a repeated call): idempotent.
						if (existingIsReady)
						{
							return;
						}

						// Registered but not ready yet: refresh the registration (tags, registeredBy) below.
					}
					else if (existingService is UnityEngine.Object existingObject && existingObject == null)
					{
						// The previous holder was destroyed without unregistering. It can never be used
						// again, so the new instance replaces it.
						_readyServices.Remove(serviceType);
						_registeredServices.Remove(serviceType);
						_dependencyGraph.InvalidateTarget(serviceType);
#if UNITY_EDITOR
						if (ServiceKitSettings.Instance.DebugLogging)
						{
							Debug.Log($"[ServiceKit] Replaced destroyed holder of {serviceType.Name} with a new instance");
						}
#endif
					}
					else
					{
						// Previously a ready holder silently won (and the new instance's ReadyService then
						// threw), and a not-ready holder was silently overwritten. Both hid real bugs, such
						// as a scene loaded twice or a service never unregistered.
						throw new ServiceAlreadyRegisteredException(serviceType, existingService, service, existingIsReady);
					}
				}

				var serviceInfo = CreateServiceInfo(service, serviceType, registeredBy, tags);

				// Track circular dependency exemption
				if (exemptFromCircularDependencyCheck)
				{
					_dependencyGraph.AddCircularDependencyExemption(serviceType);
#if UNITY_EDITOR
					if (ServiceKitSettings.Instance.DebugLogging)
					{
						Debug.Log($"[ServiceKit] Service {serviceType.Name} is exempt from circular dependency checks");
					}
#endif
				}

				// Analyze dependencies and check for circular dependencies at registration time
				if (!exemptFromCircularDependencyCheck)
				{
					var fieldsToInject = GetInjectableFields(service.GetType());
					_dependencyGraph.UpdateForRegistration(serviceType, fieldsToInject);

					var circularDependency = _dependencyGraph.DetectCircularDependencyAtRegistration(serviceType);
					if (circularDependency != null)
					{
						_dependencyGraph.AddCircularDependencyError(serviceType);
						_dependencyGraph.MarkAllInPathAsError(circularDependency.TypesInPath);

#if UNITY_EDITOR
						if (ServiceKitSettings.Instance.DebugLogging)
						{
							Debug.LogError($"[ServiceKit] Circular dependency detected during registration: {circularDependency.Path}");
						}
#endif
					}
				}

				if (service is MonoBehaviour monoBehaviour && monoBehaviour != null)
				{
					TrackServiceScene(monoBehaviour);
				}

				var registeredInfo = new RegisteredServiceInfo
				{
					ServiceInfo = serviceInfo
				};
#if UNITY_EDITOR
				registeredInfo.RegisteredAt = DateTime.Now;
#endif
				_registeredServices[serviceType] = registeredInfo;

#if UNITY_EDITOR
				if (ServiceKitSettings.Instance.DebugLogging)
				{
					Debug.Log($"[ServiceKit] Registered {serviceType.Name} (not ready yet) from scene '{serviceInfo.DebugData.SceneName}' by {registeredBy}");
				}
#endif
			}
		}

		public void ReadyService<T>() where T : class
		{
			ReadyService(typeof(T));
		}

		public void ReadyService(Type serviceType)
		{
			ReadyServiceCore(serviceType, null, throwIfNotRegistered: true);
		}

		/// <summary>
		/// Marks <paramref name="serviceType"/> ready only if <paramref name="instance"/> is the instance
		/// registered for it. Returns false, without changing anything, if another instance (or nothing)
		/// holds the registration.
		/// </summary>
		public bool ReadyServiceInstance(Type serviceType, object instance)
		{
			if (instance == null) throw new ArgumentNullException(nameof(instance));
			return ReadyServiceCore(serviceType, instance, throwIfNotRegistered: false);
		}

		private bool ReadyServiceCore(Type serviceType, object requiredInstance, bool throwIfNotRegistered)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));

			RegisteredServiceInfo registeredInfo;

			lock (_lock)
			{
				if (_readyServices.TryGetValue(serviceType, out var readyInfo))
				{
					if (requiredInstance != null && !ReferenceEquals(readyInfo.Service, requiredInstance))
					{
						return false;
					}
#if UNITY_EDITOR
					if (ServiceKitSettings.Instance.DebugLogging)
					{
						Debug.LogWarning($"Service {serviceType.Name} is already ready");
					}
#endif
					return true;
				}

				if (!_registeredServices.TryGetValue(serviceType, out registeredInfo))
				{
					if (throwIfNotRegistered)
					{
						throw new InvalidOperationException($"Cannot ready service {serviceType.Name} - it must be registered first");
					}

					return false;
				}

				if (requiredInstance != null && !ReferenceEquals(registeredInfo.ServiceInfo.Service, requiredInstance))
				{
					return false;
				}

				_registeredServices.Remove(serviceType);
				_readyServices[serviceType] = registeredInfo.ServiceInfo;

#if UNITY_EDITOR
				if (ServiceKitSettings.Instance.DebugLogging)
				{
					var initTime = (DateTime.Now - registeredInfo.RegisteredAt).TotalMilliseconds;
					Debug.Log($"[ServiceKit] Service {serviceType.Name} is now READY (init took {initTime:F0}ms)");
				}
#endif
			}

			CompleteAwaiters(serviceType, registeredInfo.ServiceInfo.Service);
			return true;
		}

		/// <summary>
		/// True if <paramref name="instance"/> is the instance registered (ready or not) for
		/// <paramref name="serviceType"/>.
		/// </summary>
		public bool IsRegisteredInstance(Type serviceType, object instance)
		{
			if (serviceType == null || instance == null) return false;

			lock (_lock)
			{
				return TryGetHolder(serviceType, out var holder, out _) && ReferenceEquals(holder, instance);
			}
		}

		// Caller must hold _lock.
		private bool TryGetHolder(Type serviceType, out object holder, out bool isReady)
		{
			if (_readyServices.TryGetValue(serviceType, out var readyInfo))
			{
				holder = readyInfo.Service;
				isReady = true;
				return true;
			}

			if (_registeredServices.TryGetValue(serviceType, out var registeredInfo))
			{
				holder = registeredInfo.ServiceInfo.Service;
				isReady = false;
				return true;
			}

			holder = null;
			isReady = false;
			return false;
		}

		/// <summary>
		/// The locator that answers lookups of <paramref name="serviceType"/>: this one. A
		/// <see cref="ScopedServiceKitLocator"/> answers the types it holds and passes the rest to its parent.
		/// </summary>
		private protected virtual ServiceKitLocator LocatorFor(Type serviceType)
		{
			return this;
		}

		/// <summary>True if this locator itself holds a registration of <paramref name="serviceType"/>, ready or not.</summary>
		private protected bool IsRegisteredHere(Type serviceType)
		{
			lock (_lock)
			{
				return _registeredServices.ContainsKey(serviceType) || _readyServices.ContainsKey(serviceType);
			}
		}

		// Caller must hold _lock.
		private bool TryGetServiceInfo(Type serviceType, out ServiceInfo serviceInfo)
		{
			if (_readyServices.TryGetValue(serviceType, out serviceInfo))
			{
				return true;
			}

			if (_registeredServices.TryGetValue(serviceType, out var registeredInfo))
			{
				serviceInfo = registeredInfo.ServiceInfo;
				return true;
			}

			return false;
		}

		/// <summary>
		/// Makes <paramref name="owner"/> the owner of <paramref name="instance"/>'s registration of
		/// <paramref name="serviceType"/>. When the scene unloads, the registration is removed and the service is
		/// disposed if it is <see cref="IDisposable"/> and provides no other type. Returns false and changes
		/// nothing if <paramref name="instance"/> does not hold the registration. Main thread only.
		/// </summary>
		public bool SetServiceOwner(Type serviceType, object instance, Scene owner)
		{
			if (!owner.IsValid())
			{
				throw new ArgumentException("The owner scene is not valid: it is not loaded, or has already unloaded.", nameof(owner));
			}

			return TryAssignOwner(serviceType, instance, owner, null);
		}

		/// <summary>
		/// Makes <paramref name="owner"/> the owner of <paramref name="instance"/>'s registration of
		/// <paramref name="serviceType"/>. When the owner is destroyed, the registration is removed and the service
		/// is disposed if it is <see cref="IDisposable"/> and provides no other type. Returns false and changes
		/// nothing if <paramref name="instance"/> does not hold the registration. Main thread only.
		/// This happens as the owner is destroyed if it has run Awake. Unity raises no destroy signal for a
		/// MonoBehaviour whose Awake never ran (never active, or in edit mode), so then it happens at the next
		/// scene unload or <see cref="CleanupDestroyedServices"/>.
		/// </summary>
		public bool SetServiceOwner(Type serviceType, object instance, MonoBehaviour owner)
		{
			if (owner == null)
			{
				throw new ArgumentNullException(nameof(owner), "The owner is null or has been destroyed.");
			}

			if (!TryAssignOwner(serviceType, instance, null, owner)) return false;

			ListenForOwnerDestruction(owner);
			return true;
		}

		private bool TryAssignOwner(Type serviceType, object instance, Scene? ownerScene, MonoBehaviour ownerBehaviour)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));
			if (instance == null) throw new ArgumentNullException(nameof(instance));

			lock (_lock)
			{
				if (!TryGetServiceInfo(serviceType, out var serviceInfo) || !ReferenceEquals(serviceInfo.Service, instance))
				{
					return false;
				}

				serviceInfo.OwnerScene = ownerScene;
				serviceInfo.OwnerBehaviour = ownerBehaviour;
				RefreshSceneData(serviceInfo);
				return true;
			}
		}

		private void ListenForOwnerDestruction(MonoBehaviour owner)
		{
			lock (_lock)
			{
				if (_ownerSubscriptions.ContainsKey(owner)) return;
			}

			// Registered outside the lock, because the callback takes it when the owner is destroyed.
			var subscription = owner.destroyCancellationToken.Register(() => RemoveServicesOwnedBy(owner));

			lock (_lock)
			{
				_ownerSubscriptions[owner] = subscription;
			}
		}

		private void RemoveServicesOwnedBy(MonoBehaviour owner)
		{
			lock (_lock)
			{
				_ownerSubscriptions.Remove(owner);
			}

			RemoveServices(serviceInfo => ReferenceEquals(serviceInfo.OwnerBehaviour, owner));
		}

		// An owner whose Awake never ran raises no destroy signal, so its subscription is dropped here instead.
		private void ForgetDestroyedOwners()
		{
			var destroyedOwners = new List<MonoBehaviour>();
			var subscriptionsToDispose = new List<CancellationTokenRegistration>();

			lock (_lock)
			{
				foreach (var kvp in _ownerSubscriptions)
				{
					if (kvp.Key != null) continue;

					destroyedOwners.Add(kvp.Key);
					subscriptionsToDispose.Add(kvp.Value);
				}

				foreach (var owner in destroyedOwners)
				{
					_ownerSubscriptions.Remove(owner);
				}
			}

			foreach (var subscription in subscriptionsToDispose)
			{
				subscription.Dispose();
			}
		}

		public void RegisterAndReadyService<T>(T service, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, false, null, registeredBy);
			ReadyService<T>();
		}

		public void RegisterAndReadyService<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, false, tags, registeredBy);
			ReadyService<T>();
		}

		public void RegisterAndReadyServiceWithCircularExemption<T>(T service, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, true, null, registeredBy);
			ReadyService<T>();
		}

		public void RegisterAndReadyServiceWithCircularExemption<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class
		{
			RegisterService(service, true, tags, registeredBy);
			ReadyService<T>();
		}

		// Fluent registration API
		public IServiceRegistrationBuilder Register<T>(T service, [CallerMemberName] string registeredBy = null) where T : class
		{
			return new ServiceRegistrationBuilder(this, service, registeredBy);
		}

		public IServiceRegistrationBuilder Register(object service, [CallerMemberName] string registeredBy = null)
		{
			return new ServiceRegistrationBuilder(this, service, registeredBy);
		}

		public T GetService<T>() where T : class
		{
			return GetService(typeof(T)) as T;
		}

		public object GetService(Type serviceType)
		{
			var locator = LocatorFor(serviceType);
			if (!ReferenceEquals(locator, this)) return locator.GetService(serviceType);

			lock (_lock)
			{
				return _readyServices.TryGetValue(serviceType, out var serviceInfo)
					? serviceInfo.Service
					: null;
			}
		}

		public bool IsServiceRegistered<T>() where T : class
		{
			return IsServiceRegistered(typeof(T));
		}

		public bool IsServiceRegistered(Type serviceType)
		{
			var locator = LocatorFor(serviceType);
			if (!ReferenceEquals(locator, this)) return locator.IsServiceRegistered(serviceType);

			return IsRegisteredHere(serviceType);
		}

		public bool IsServiceReady<T>() where T : class
		{
			return IsServiceReady(typeof(T));
		}

		public bool IsServiceReady(Type serviceType)
		{
			var locator = LocatorFor(serviceType);
			if (!ReferenceEquals(locator, this)) return locator.IsServiceReady(serviceType);

			lock (_lock)
			{
				return _readyServices.ContainsKey(serviceType);
			}
		}

		public bool IsServiceCircularDependencyExempt<T>() where T : class
		{
			return IsServiceCircularDependencyExempt(typeof(T));
		}

		public bool IsServiceCircularDependencyExempt(Type serviceType)
		{
			return _dependencyGraph.IsCircularDependencyExempt(serviceType);
		}

		public bool HasCircularDependencyError<T>() where T : class
		{
			return HasCircularDependencyError(typeof(T));
		}

		public bool HasCircularDependencyError(Type serviceType)
		{
			return _dependencyGraph.HasCircularDependencyError(serviceType);
		}

		public bool TryGetService<T>(out T service) where T : class
		{
			if (TryGetService(typeof(T), out var serviceObj))
			{
				service = serviceObj as T;
				return service != null;
			}

			service = null;
			return false;
		}

		public bool TryGetService(Type serviceType, out object service)
		{
			var locator = LocatorFor(serviceType);
			if (!ReferenceEquals(locator, this)) return locator.TryGetService(serviceType, out service);

			lock (_lock)
			{
				if (_readyServices.TryGetValue(serviceType, out var serviceInfo))
				{
					service = serviceInfo.Service;
					return service != null;
				}

				service = null;
				return false;
			}
		}

		/// <summary>
		/// Atomically checks if a service is ready, registered-but-not-ready, or not registered.
		/// Prevents race conditions when the caller needs to distinguish all three states.
		/// </summary>
		public ServiceResolutionStatus TryResolveService(Type serviceType, out object service)
		{
			var locator = LocatorFor(serviceType);
			if (!ReferenceEquals(locator, this)) return locator.TryResolveService(serviceType, out service);

			lock (_lock)
			{
				if (_readyServices.TryGetValue(serviceType, out var serviceInfo))
				{
					service = serviceInfo.Service;
					return ServiceResolutionStatus.Ready;
				}

				service = null;

				if (_registeredServices.ContainsKey(serviceType))
				{
					return ServiceResolutionStatus.RegisteredNotReady;
				}

				return ServiceResolutionStatus.NotRegistered;
			}
		}

#if SERVICEKIT_UNITASK
		public async UniTask<T> GetServiceAsync<T>(CancellationToken cancellationToken = default) where T : class
#else
		public async Task<T> GetServiceAsync<T>(CancellationToken cancellationToken = default) where T : class
#endif
		{
			var service = await GetServiceAsync(typeof(T), cancellationToken);
			return service as T;
		}

		/// <summary>
		/// Waits until <paramref name="serviceType"/> is registered and ready, and returns it. A caller that passes
		/// a cancellable token decides how long to wait. Without one, the wait gives up with a
		/// <see cref="TimeoutException"/> after ServiceKitSettings.DefaultTimeout seconds (wall-clock time), so a
		/// service that never arrives fails loudly instead of hanging the caller. To wait with no time limit, pass
		/// a token, such as destroyCancellationToken or Application.exitCancellationToken. Fails with
		/// <see cref="ServiceUnregisteredException"/> if the service is removed while the caller waits.
		/// </summary>
#if SERVICEKIT_UNITASK
		public UniTask<object> GetServiceAsync(Type serviceType, CancellationToken cancellationToken = default)
#else
		public Task<object> GetServiceAsync(Type serviceType, CancellationToken cancellationToken = default)
#endif
		{
			return WaitForServiceAsync(serviceType, cancellationToken);
		}

		/// <summary>
		/// The body of <see cref="GetServiceAsync(Type, CancellationToken)"/>: waits in this locator. A
		/// <see cref="ScopedServiceKitLocator"/> also waits in its parent.
		/// </summary>
#if SERVICEKIT_UNITASK
		private protected virtual async UniTask<object> WaitForServiceAsync(Type serviceType, CancellationToken cancellationToken)
#else
		private protected virtual async Task<object> WaitForServiceAsync(Type serviceType, CancellationToken cancellationToken)
#endif
		{
			ServiceWaiter waiter;

			lock (_lock)
			{
				if (_readyServices.TryGetValue(serviceType, out var serviceInfo))
				{
					return serviceInfo.Service;
				}

				waiter = CreateWaiter();
				AddWaiter(serviceType, waiter);
			}

			using var defaultTimeout = StartDefaultTimeout(cancellationToken, out var defaultTimeoutSeconds);
			var waitToken = defaultTimeout?.Token ?? cancellationToken;

			try
			{
				using (waitToken.Register(() => waiter.TrySetCanceled()))
				{
					return await waiter.Task;
				}
			}
			catch (OperationCanceledException exception)
			{
				// The service may have become ready as the wait was cancelled.
				if (TryGetReadyService(serviceType, out var readyService)) return readyService;

				if (defaultTimeout != null && defaultTimeout.IsCancellationRequested)
				{
					throw new TimeoutException(BuildWaitTimeoutMessage(serviceType, defaultTimeoutSeconds));
				}

				// Neither the caller nor the timeout cancelled the wait, so the service was removed. UniTask reports
				// a waiter failed with an OperationCanceledException as a plain cancellation; restore the type.
				if (!cancellationToken.IsCancellationRequested && !(exception is ServiceUnregisteredException))
				{
					throw new ServiceUnregisteredException(serviceType);
				}

				throw;
			}
			finally
			{
				// Leave nothing behind: a cancelled or timed-out caller's waiter is still listed.
				RemoveWaiter(serviceType, waiter);
			}
		}

		private bool TryGetReadyService(Type serviceType, out object service)
		{
			lock (_lock)
			{
				if (_readyServices.TryGetValue(serviceType, out var serviceInfo))
				{
					service = serviceInfo.Service;
					return true;
				}
			}

			service = null;
			return false;
		}

		/// <summary>
		/// Starts the default timeout for a wait whose caller passed no cancellable token. Returns null when the
		/// caller's token decides how long to wait, or when DefaultTimeout is not positive.
		/// </summary>
		private protected static CancellationTokenSource StartDefaultTimeout(CancellationToken callerToken, out float timeoutSeconds)
		{
			timeoutSeconds = callerToken.CanBeCanceled ? 0f : ServiceKitSettings.Instance.DefaultTimeout;
			return timeoutSeconds > 0f ? new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds)) : null;
		}

		private protected string BuildWaitTimeoutMessage(Type serviceType, float timeoutSeconds)
		{
			var state = IsServiceRegistered(serviceType) ? "is registered but never became ready" : "was never registered";
			return $"Timed out after {timeoutSeconds:0.##}s waiting for {serviceType.Name}: it {state}. " +
				"Pass a cancellable token to GetServiceAsync to wait longer, or change DefaultTimeout in ServiceKit Settings.";
		}

		[System.Obsolete("Use Inject(target) or the InjectAsync(target, token) extension method instead.")]
		public IServiceInjectionBuilder InjectServicesAsync(object target)
		{
			return new ServiceInjectionBuilder(this, target, _dependencyGraph);
		}

		public IServiceInjectionBuilder Inject(object target)
		{
			return new ServiceInjectionBuilder(this, target, _dependencyGraph);
		}

		public void UnregisterService<T>() where T : class
		{
			UnregisterService(typeof(T));
		}

		public void UnregisterService(Type serviceType)
		{
			UnregisterServiceCore(serviceType, null);
		}

		/// <summary>
		/// Unregisters <paramref name="serviceType"/> only if <paramref name="instance"/> is the instance
		/// registered for it, so tearing down an old provider cannot remove a newer one that replaced it.
		/// Returns true if the registration was removed.
		/// </summary>
		public bool UnregisterServiceInstance(Type serviceType, object instance)
		{
			if (instance == null) throw new ArgumentNullException(nameof(instance));
			return UnregisterServiceCore(serviceType, instance);
		}

		private bool UnregisterServiceCore(Type serviceType, object requiredInstance)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));

			List<ServiceWaiter> waitersToFail = null;
			bool removed;

			lock (_lock)
			{
				if (requiredInstance != null
					&& !(TryGetHolder(serviceType, out var holder, out _) && ReferenceEquals(holder, requiredInstance)))
				{
					return false;
				}

				removed = _readyServices.Remove(serviceType) || _registeredServices.Remove(serviceType);

				_dependencyGraph.RemoveCircularDependencyExemption(serviceType);
				_dependencyGraph.InvalidateTarget(serviceType);

#if UNITY_EDITOR
				if (removed && ServiceKitSettings.Instance.DebugLogging)
				{
					Debug.Log($"[ServiceKit] Unregistered {serviceType.Name}");
				}
#endif

				// Fail waiters only when a registration was removed. Unregistering a type that was never
				// registered must not fail callers that are waiting for it to arrive.
				if (removed)
				{
					waitersToFail = TakeWaiters(serviceType);
				}
			}

			if (!removed) return false;

			// Fail outside the lock so waiter continuations never run while _lock is held.
			// A typed exception lets injection distinguish "service unregistered" from a timeout.
			FailWaiters(serviceType, waitersToFail);
			return true;
		}

		public string GetServiceStatus<T>() where T : class
		{
			return GetServiceStatus(typeof(T));
		}

		public string GetServiceStatus(Type serviceType)
		{
			lock (_lock)
			{
				if (_readyServices.ContainsKey(serviceType))
				{
					return "Ready";
				}

				if (_registeredServices.TryGetValue(serviceType, out var info))
				{
#if UNITY_EDITOR
					var waitTime = (DateTime.Now - info.RegisteredAt).TotalSeconds;
					return $"Registered (waiting {waitTime:F1}s)";
#else
					return "Registered";
#endif
				}

				return "Not registered";
			}
		}

		public IReadOnlyList<ServiceInfo> GetAllServices()
		{
			lock (_lock)
			{
				var allServices = ServiceKitObjectPool.RentServiceInfoList();
				try
				{
					foreach (var kvp in _readyServices)
					{
#if UNITY_EDITOR
						kvp.Value.DebugData.State = "Ready";
#endif
						allServices.Add(kvp.Value);
					}

					foreach (var kvp in _registeredServices)
					{
#if UNITY_EDITOR
						kvp.Value.ServiceInfo.DebugData.State = "Registered";
#endif
						allServices.Add(kvp.Value.ServiceInfo);
					}

					var result = new List<ServiceInfo>(allServices);
					return result;
				}
				finally
				{
					ServiceKitObjectPool.ReturnServiceInfoList(allServices);
				}
			}
		}

		/// <summary>
		/// Services that belong to a loaded scene named <paramref name="sceneName"/>: MonoBehaviour services
		/// whose GameObject is in it now, and services owned by it (or by a MonoBehaviour in it). Uses runtime
		/// scene data, so it works in player builds as well as the editor. Main thread only.
		/// </summary>
		public IReadOnlyList<ServiceInfo> GetServicesInScene(string sceneName)
		{
			var sceneHandles = new HashSet<int>();
			for (var i = 0; i < SceneManager.sceneCount; i++)
			{
				var scene = SceneManager.GetSceneAt(i);
				if (scene.name == sceneName)
				{
					sceneHandles.Add(scene.handle);
				}
			}

			return CollectServices(info =>
			{
				RefreshSceneData(info);
				return info.SceneHandle != -1 && sceneHandles.Contains(info.SceneHandle);
			});
		}

		/// <summary>
		/// Services whose GameObject (or owner) is in the DontDestroyOnLoad scene now, including services that
		/// moved there after registering. Uses runtime data, so it works in player builds as well as the
		/// editor. Main thread only.
		/// </summary>
		public IReadOnlyList<ServiceInfo> GetDontDestroyOnLoadServices()
		{
			return CollectServices(info =>
			{
				RefreshSceneData(info);
				return info.IsDontDestroyOnLoad;
			});
		}

		private IReadOnlyList<ServiceInfo> CollectServices(Func<ServiceInfo, bool> predicate)
		{
			lock (_lock)
			{
				var services = ServiceKitObjectPool.RentServiceInfoList();
				try
				{
					foreach (var kvp in _readyServices)
					{
						if (predicate(kvp.Value))
						{
							services.Add(kvp.Value);
						}
					}

					foreach (var kvp in _registeredServices)
					{
						if (predicate(kvp.Value.ServiceInfo))
						{
							services.Add(kvp.Value.ServiceInfo);
						}
					}

					return new List<ServiceInfo>(services);
				}
				finally
				{
					ServiceKitObjectPool.ReturnServiceInfoList(services);
				}
			}
		}

		/// <summary>
		/// Removes the services that belong to <paramref name="scene"/>: MonoBehaviour services whose GameObject
		/// is in it now, services owned by it (disposed if they are <see cref="IDisposable"/>), and any service
		/// whose object or owner has been destroyed. Plain C# services without an owner and DontDestroyOnLoad
		/// services stay. Main thread only.
		/// </summary>
		public void UnregisterServicesFromScene(Scene scene)
		{
			RemoveServices(serviceInfo => ShouldRemoveOnSceneUnload(serviceInfo, scene));
			ForgetDestroyedOwners();

			lock (_lock)
			{
				_trackedScenes.Remove(scene);
			}
		}

		// Main thread only: reads the live scene of the service's GameObject or of its owner.
		private static bool ShouldRemoveOnSceneUnload(ServiceInfo serviceInfo, Scene scene)
		{
			// A destroyed service, or one whose owner was destroyed, can never be used again.
			if (IsDestroyedUnityObject(serviceInfo.Service) || IsOwnerDestroyed(serviceInfo)) return true;

			// Decide from where the service is now, not where it registered: a ServiceKitBehaviour registers in
			// Awake and may move itself to DontDestroyOnLoad (or another scene) afterwards, in InitializeService.
			RefreshSceneData(serviceInfo);
			if (serviceInfo.IsDontDestroyOnLoad) return false;

			return serviceInfo.SceneHandle != -1 && serviceInfo.SceneHandle == scene.handle;
		}

		/// <summary>
		/// Removes services whose object, or owner, has been destroyed. Owned services are disposed if they are
		/// <see cref="IDisposable"/>.
		/// </summary>
		public void CleanupDestroyedServices()
		{
			RemoveServices(serviceInfo => IsDestroyedUnityObject(serviceInfo.Service) || IsOwnerDestroyed(serviceInfo));
			ForgetDestroyedOwners();
		}

		/// <summary>
		/// Removes every registration that matches <paramref name="shouldRemove"/> (run under the lock), fails its
		/// waiters with <see cref="ServiceUnregisteredException"/>, and disposes the owned services it removed that
		/// provide no other type. Used when scenes unload, owners are destroyed and destroyed services are
		/// cleaned up.
		/// </summary>
		private void RemoveServices(Func<ServiceInfo, bool> shouldRemove)
		{
			var waitersToFail = new List<(Type type, List<ServiceWaiter> waiters)>();
			var servicesToDispose = new List<IDisposable>();

			lock (_lock)
			{
				var removedServices = new List<ServiceInfo>();

				foreach (var kvp in _readyServices)
				{
					if (shouldRemove(kvp.Value))
					{
						removedServices.Add(kvp.Value);
					}
				}

				foreach (var kvp in _registeredServices)
				{
					if (shouldRemove(kvp.Value.ServiceInfo))
					{
						removedServices.Add(kvp.Value.ServiceInfo);
					}
				}

				foreach (var serviceInfo in removedServices)
				{
					var serviceType = serviceInfo.ServiceType;
					_readyServices.Remove(serviceType);
					_registeredServices.Remove(serviceType);
					_dependencyGraph.InvalidateTarget(serviceType);

					// Fail any pending waiter so a consumer waiting on a removed service doesn't hang until
					// its timeout.
					waitersToFail.Add((serviceType, TakeWaiters(serviceType)));
				}

				CollectOwnedServicesToDispose(removedServices, servicesToDispose);
			}

			// Fail and dispose outside the lock, so neither waiter continuations nor Dispose run while _lock is held.
			foreach (var (type, waiters) in waitersToFail)
			{
				FailWaiters(type, waiters);
			}

			DisposeServices(servicesToDispose);
		}

		// Caller must hold _lock. Only owned services are disposed: their owner has gone, so nobody else will.
		// A service the caller unregisters by hand, or one without an owner, is never disposed by ServiceKit.
		private void CollectOwnedServicesToDispose(List<ServiceInfo> removedServices, List<IDisposable> servicesToDispose)
		{
			foreach (var serviceInfo in removedServices)
			{
				if (!serviceInfo.HasOwner) continue;
				if (serviceInfo.Service is UnityEngine.Object) continue;
				if (!(serviceInfo.Service is IDisposable disposable)) continue;
				if (servicesToDispose.Exists(service => ReferenceEquals(service, disposable))) continue;
				if (ProvidesAnyType(serviceInfo.Service)) continue;

				servicesToDispose.Add(disposable);
			}
		}

		// Caller must hold _lock.
		private bool ProvidesAnyType(object service)
		{
			foreach (var kvp in _readyServices)
			{
				if (ReferenceEquals(kvp.Value.Service, service)) return true;
			}

			foreach (var kvp in _registeredServices)
			{
				if (ReferenceEquals(kvp.Value.ServiceInfo.Service, service)) return true;
			}

			return false;
		}

		private static void DisposeServices(List<IDisposable> services)
		{
			foreach (var service in services)
			{
				try
				{
					service.Dispose();
				}
				catch (Exception exception)
				{
					// One failing service must not stop the others being disposed, or break the scene unload.
					Debug.LogException(exception);
				}
			}
		}

		private static bool IsDestroyedUnityObject(object service)
		{
			return service is UnityEngine.Object unityObject && unityObject == null;
		}

		private static bool IsOwnerDestroyed(ServiceInfo serviceInfo)
		{
			return !ReferenceEquals(serviceInfo.OwnerBehaviour, null) && serviceInfo.OwnerBehaviour == null;
		}

		// Caller must hold _lock. Main thread only: reads the live GameObject's scene.
		private static void RefreshSceneData(ServiceInfo serviceInfo)
		{
			var hasScene = TryGetCurrentScene(serviceInfo, out var scene);
			serviceInfo.SceneHandle = hasScene ? scene.handle : -1;
			serviceInfo.IsDontDestroyOnLoad = hasScene && IsDontDestroyOnLoadScene(scene);

#if UNITY_EDITOR
			serviceInfo.DebugData.SceneHandle = serviceInfo.SceneHandle;
			serviceInfo.DebugData.IsDontDestroyOnLoad = serviceInfo.IsDontDestroyOnLoad;
			if (hasScene)
			{
				serviceInfo.DebugData.SceneName = scene.name;
			}
#endif
		}

		// The scene a service belongs to now: its owner scene, else the scene of its owner MonoBehaviour,
		// else the scene of its own MonoBehaviour. False for a plain C# service without a live owner.
		private static bool TryGetCurrentScene(ServiceInfo serviceInfo, out Scene scene)
		{
			if (serviceInfo.OwnerScene.HasValue)
			{
				scene = serviceInfo.OwnerScene.Value;
				return true;
			}

			var sceneObject = serviceInfo.OwnerBehaviour != null
				? serviceInfo.OwnerBehaviour
				: serviceInfo.Service as MonoBehaviour;

			if (sceneObject != null)
			{
				scene = sceneObject.gameObject.scene;
				return true;
			}

			scene = default;
			return false;
		}

		// Both DontDestroyOnLoad and addressable scenes have buildIndex == -1,
		// so we check both name and buildIndex to reduce false positives.
		private static bool IsDontDestroyOnLoadScene(Scene scene)
		{
			return scene.name == DontDestroyOnLoadSceneName && scene.buildIndex == -1;
		}

		public void ClearServices()
		{
			var waitersToFail = new List<(Type type, List<ServiceWaiter> waiters)>();
			CancellationTokenRegistration[] ownerSubscriptions;

			lock (_lock)
			{
				// Collect pending waiters; they are failed after releasing the lock.
				foreach (var kvp in _serviceAwaiters)
				{
					waitersToFail.Add((kvp.Key, kvp.Value));
				}
				_serviceAwaiters.Clear();

				_readyServices.Clear();
				_registeredServices.Clear();
				_trackedScenes.Clear();

				ownerSubscriptions = _ownerSubscriptions.Values.ToArray();
				_ownerSubscriptions.Clear();

				// Clear dependency graph and exemptions
				_dependencyGraph.ClearAll();
			}

			foreach (var subscription in ownerSubscriptions)
			{
				subscription.Dispose();
			}

			// Fail outside the lock so waiter continuations never run while _lock is held.
			foreach (var (type, waiters) in waitersToFail)
			{
				try
				{
					FailWaiters(type, waiters);
				}
				catch
				{
					// Ignore any exceptions during cleanup
				}
			}
		}

		private static ServiceInfo CreateServiceInfo(object service, Type type, string registeredBy, ServiceTag[] tags = null)
		{
			var info = new ServiceInfo
			{
				Service = service,
				ServiceType = type
			};

			if (tags != null && tags.Length > 0)
			{
				info.Tags.AddRange(tags);
			}

			// Runtime scene metadata (populated in all build targets so scene cleanup works in players).
			if (service is MonoBehaviour sceneBehaviour && sceneBehaviour != null)
			{
				var scene = sceneBehaviour.gameObject.scene;
				info.SceneHandle = scene.handle;
				info.IsDontDestroyOnLoad = IsDontDestroyOnLoadScene(scene);
			}
			else
			{
				info.SceneHandle = -1;
			}

#if UNITY_EDITOR
			info.DebugData.RegisteredAt = DateTime.Now;
			info.DebugData.RegisteredBy = registeredBy ?? "Unknown";

			if (service is MonoBehaviour monoBehaviour && monoBehaviour != null)
			{
				var scene = monoBehaviour.gameObject.scene;
				info.DebugData.SceneName = scene.name;
				info.DebugData.SceneHandle = scene.handle;
				info.DebugData.IsDontDestroyOnLoad = info.IsDontDestroyOnLoad;
			}
			else
			{
				info.DebugData.SceneName = "Non-MonoBehaviour";
				info.DebugData.SceneHandle = -1;
			}
#endif

			return info;
		}

		private static void ValidateServiceNotNull<T>(T service, string registeredBy) where T : class
		{
			if (service != null) return;

			var serviceType = typeof(T);
			var callerType = registeredBy != null ? GetCallerTypeFromStackTrace() : null;

			if (serviceType.IsInterface && callerType != null)
			{
				ThrowDetailedInterfaceImplementationError(serviceType, callerType);
			}

			throw new ArgumentNullException(nameof(service),
				$"Service registration failed for type '{serviceType.Name}'. The service object cannot be null.");
		}

		private static void ValidateServiceNotNull(Type serviceType, object service, string registeredBy)
		{
			if (serviceType == null)
			{
				throw new ArgumentNullException(nameof(serviceType), "Service type cannot be null.");
			}

			if (service != null)
			{
				// Validate that service implements the declared type
				if (!serviceType.IsInstanceOfType(service))
				{
					throw new ArgumentException(
						$"Service of type '{service.GetType().Name}' does not implement '{serviceType.Name}'.",
						nameof(service));
				}
				return;
			}

			var callerType = registeredBy != null ? GetCallerTypeFromStackTrace() : null;

			if (serviceType.IsInterface && callerType != null)
			{
				ThrowDetailedInterfaceImplementationError(serviceType, callerType);
			}

			throw new ArgumentNullException(nameof(service),
				$"Service registration failed for type '{serviceType.Name}'. The service object cannot be null.");
		}

		private static void ThrowDetailedInterfaceImplementationError(Type serviceType, Type callerType)
		{
			var sb = ServiceKitObjectPool.RentStringBuilder();
			try
			{
				sb.Append("Service registration failed for type '");
				sb.Append(serviceType.Name);
				sb.Append("'. The service object is null, which often occurs when the service class does not implement '");
				sb.Append(serviceType.Name);
				sb.Append("'. Caller type: '");
				sb.Append(callerType.Name);
				sb.Append("' Implements interfaces: [");

				var interfaces = callerType.GetInterfaces();
				for (int i = 0; i < interfaces.Length; i++)
				{
					if (i > 0) sb.Append(", ");
					sb.Append(interfaces[i].Name);
				}

				sb.Append("]. Please ensure that '");
				sb.Append(callerType.Name);
				sb.Append("' implements '");
				sb.Append(serviceType.Name);
				sb.Append("'.");

				throw new InvalidOperationException(sb.ToString());
			}
			finally
			{
				ServiceKitObjectPool.ReturnStringBuilder(sb);
			}
		}

		private void TrackServiceScene(MonoBehaviour monoBehaviour)
		{
			var scene = monoBehaviour.gameObject.scene;
			if (scene.IsValid() && !_trackedScenes.Contains(scene))
			{
				_trackedScenes.Add(scene);
			}
		}

		private void CompleteAwaiters(Type type, object service)
		{
			List<ServiceWaiter> waiters;
			lock (_lock)
			{
				waiters = TakeWaiters(type);
			}

			if (waiters == null) return;

			foreach (var waiter in waiters)
			{
				waiter.TrySetResult(service);
			}
		}

		// Caller must hold _lock.
		private void AddWaiter(Type serviceType, ServiceWaiter waiter)
		{
			if (!_serviceAwaiters.TryGetValue(serviceType, out var waiters))
			{
				waiters = new List<ServiceWaiter>();
				_serviceAwaiters[serviceType] = waiters;
			}

			waiters.Add(waiter);
		}

		// Caller must hold _lock. Removes and returns every waiter for the type, or null if there are none.
		private List<ServiceWaiter> TakeWaiters(Type serviceType)
		{
			if (!_serviceAwaiters.TryGetValue(serviceType, out var waiters)) return null;

			_serviceAwaiters.Remove(serviceType);
			return waiters;
		}

		private void RemoveWaiter(Type serviceType, ServiceWaiter waiter)
		{
			lock (_lock)
			{
				if (!_serviceAwaiters.TryGetValue(serviceType, out var waiters)) return;

				waiters.Remove(waiter);
				if (waiters.Count == 0)
				{
					_serviceAwaiters.Remove(serviceType);
				}
			}
		}

		// Call outside the lock, so waiter continuations never run while it is held.
		private static void FailWaiters(Type serviceType, List<ServiceWaiter> waiters)
		{
			if (waiters == null) return;

			foreach (var waiter in waiters)
			{
				waiter.TrySetException(new ServiceUnregisteredException(serviceType));
			}
		}

		private static ServiceWaiter CreateWaiter()
		{
#if SERVICEKIT_UNITASK
			return new ServiceWaiter();
#else
			// RunContinuationsAsynchronously so a waiter's continuation never runs on the thread that completes it,
			// for example in the middle of a scene unload.
			return new ServiceWaiter(TaskCreationOptions.RunContinuationsAsynchronously);
#endif
		}

		/// <summary>
		/// Diagnostics: how many GetServiceAsync callers are waiting for <paramref name="serviceType"/>.
		/// </summary>
		internal int CountWaiters(Type serviceType)
		{
			lock (_lock)
			{
				return _serviceAwaiters.TryGetValue(serviceType, out var waiters) ? waiters.Count : 0;
			}
		}

		private void OnSceneUnloaded(Scene scene)
		{
			if (ServiceKitSettings.Instance.AutoCleanupOnSceneUnload)
			{
				UnregisterServicesFromScene(scene);
				return;
			}

			// A service registered with an owner asked to go with it, whatever the automatic cleanup setting.
			RemoveServices(serviceInfo => serviceInfo.HasOwner && ShouldRemoveOnSceneUnload(serviceInfo, scene));
		}

		private void OnEnable()
		{
			SceneManager.sceneUnloaded += OnSceneUnloaded;
		}

		private void OnDisable()
		{
			SceneManager.sceneUnloaded -= OnSceneUnloaded;
		}

		private void OnDestroy()
		{
			// Clean up timeout manager when the locator is destroyed
#if UNITY_EDITOR
			if (!Application.isPlaying)
			{
				ServiceKitTimeoutManager.Cleanup();
			}
#endif
			ClearServices();
		}

		private List<FieldInfo> GetInjectableFields(Type serviceType)
		{
			// Cached per type (see ServiceKitReflectionCache); copy into a fresh owned list.
			return new List<FieldInfo>(ServiceKitReflectionCache.GetInjectableFields(serviceType));
		}


		private static Type GetCallerTypeFromStackTrace()
		{
			try
			{
				var stackTrace = new System.Diagnostics.StackTrace();

				for (var i = 0; i < stackTrace.FrameCount; i++)
				{
					var method = stackTrace.GetFrame(i)?.GetMethod();
					if (method?.DeclaringType == null) continue;

					var declaringType = method.DeclaringType;

					// Skip ServiceKit internal types (unless they're a user's ServiceKitBehaviour subclass)
					if (declaringType.Namespace?.StartsWith("Nonatomic.ServiceKit") ?? false)
					{
						continue;
					}

					// Check if it's a ServiceKitBehaviour derived type (user code inheriting from ServiceKitBehaviour)
					if (typeof(ServiceKitBehaviour).IsAssignableFrom(declaringType))
					{
						return declaringType;
					}

					// First non-ServiceKit frame is the caller
					return declaringType;
				}
			}
			catch
			{
				// Silently fail if we can't get stack trace
			}
			return null;
		}

#region Tag Management

		public void AddTagsToService<T>(params ServiceTag[] tags) where T : class
		{
			AddTagsToService(typeof(T), tags);
		}

		public void AddTagsToService(Type serviceType, params ServiceTag[] tags)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));
			if (tags == null || tags.Length == 0) return;

			lock (_lock)
			{
				ServiceInfo serviceInfo = null;

				if (_readyServices.TryGetValue(serviceType, out var readyInfo))
				{
					serviceInfo = readyInfo;
				}
				else if (_registeredServices.TryGetValue(serviceType, out var registeredInfo))
				{
					serviceInfo = registeredInfo.ServiceInfo;
				}

				if (serviceInfo == null) return;

				foreach (var tag in tags)
				{
					if (!string.IsNullOrWhiteSpace(tag.name) && !serviceInfo.Tags.Any(t => t.name == tag.name))
					{
						serviceInfo.Tags.Add(tag);
					}
				}
			}
		}

		public void RemoveTagsFromService<T>(params string[] tags) where T : class
		{
			RemoveTagsFromService(typeof(T), tags);
		}

		public void RemoveTagsFromService(Type serviceType, params string[] tags)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));
			if (tags == null || tags.Length == 0) return;

			lock (_lock)
			{
				ServiceInfo serviceInfo = null;

				if (_readyServices.TryGetValue(serviceType, out var readyInfo))
				{
					serviceInfo = readyInfo;
				}
				else if (_registeredServices.TryGetValue(serviceType, out var registeredInfo))
				{
					serviceInfo = registeredInfo.ServiceInfo;
				}

				if (serviceInfo == null) return;

				foreach (var tagName in tags)
				{
					serviceInfo.Tags.RemoveAll(t => t.name == tagName);
				}
			}
		}

		public IReadOnlyList<string> GetServiceTags<T>() where T : class
		{
			return GetServiceTags(typeof(T));
		}

		public IReadOnlyList<string> GetServiceTags(Type serviceType)
		{
			if (serviceType == null) throw new ArgumentNullException(nameof(serviceType));

			lock (_lock)
			{
				ServiceInfo serviceInfo = null;

				if (_readyServices.TryGetValue(serviceType, out var readyInfo))
				{
					serviceInfo = readyInfo;
				}
				else if (_registeredServices.TryGetValue(serviceType, out var registeredInfo))
				{
					serviceInfo = registeredInfo.ServiceInfo;
				}

				if (serviceInfo?.Tags == null || serviceInfo.Tags.Count == 0)
				{
					return new List<string>().AsReadOnly();
				}

				var tagNames = new List<string>(serviceInfo.Tags.Count);
				foreach (var tag in serviceInfo.Tags)
				{
					tagNames.Add(tag.name);
				}
				return tagNames.AsReadOnly();
			}
		}

		public IReadOnlyList<ServiceInfo> GetServicesWithTag(string tag)
		{
			if (string.IsNullOrWhiteSpace(tag)) return new List<ServiceInfo>().AsReadOnly();

			lock (_lock)
			{
				var result = new List<ServiceInfo>();

				foreach (var kvp in _readyServices)
				{
					if (kvp.Value.Tags.Any(t => t.name == tag))
					{
						result.Add(kvp.Value);
					}
				}

				foreach (var kvp in _registeredServices)
				{
					if (kvp.Value.ServiceInfo.Tags.Any(t => t.name == tag) && !result.Contains(kvp.Value.ServiceInfo))
					{
						result.Add(kvp.Value.ServiceInfo);
					}
				}

				return result.AsReadOnly();
			}
		}

		public IReadOnlyList<ServiceInfo> GetServicesWithAnyTag(params string[] tags)
		{
			if (tags == null || tags.Length == 0) return new List<ServiceInfo>().AsReadOnly();

			lock (_lock)
			{
				var result = ServiceKitObjectPool.RentServiceInfoList();
				try
				{
					var hasValidTags = false;
					for (int i = 0; i < tags.Length; i++)
					{
						if (!string.IsNullOrWhiteSpace(tags[i]))
						{
							hasValidTags = true;
							break;
						}
					}
					
					if (!hasValidTags) return new List<ServiceInfo>().AsReadOnly();

					foreach (var kvp in _readyServices)
					{
						if (HasAnyTag(kvp.Value.Tags, tags))
						{
							result.Add(kvp.Value);
						}
					}

					foreach (var kvp in _registeredServices)
					{
						if (HasAnyTag(kvp.Value.ServiceInfo.Tags, tags) && !result.Contains(kvp.Value.ServiceInfo))
						{
							result.Add(kvp.Value.ServiceInfo);
						}
					}

					var finalResult = new List<ServiceInfo>(result);
					return finalResult.AsReadOnly();
				}
				finally
				{
					ServiceKitObjectPool.ReturnServiceInfoList(result);
				}
			}
		}

		private static bool HasAnyTag(List<ServiceTag> serviceTags, string[] searchTags)
		{
			if (serviceTags == null || serviceTags.Count == 0) return false;
			
			for (int i = 0; i < serviceTags.Count; i++)
			{
				for (int j = 0; j < searchTags.Length; j++)
				{
					if (!string.IsNullOrWhiteSpace(searchTags[j]) && serviceTags[i].name == searchTags[j])
					{
						return true;
					}
				}
			}
			return false;
		}

		public IReadOnlyList<ServiceInfo> GetServicesWithAllTags(params string[] tags)
		{
			if (tags == null || tags.Length == 0) return new List<ServiceInfo>().AsReadOnly();

			lock (_lock)
			{
				var result = new List<ServiceInfo>();
				var validTags = tags.Where(t => !string.IsNullOrWhiteSpace(t)).ToList();
				if (validTags.Count == 0) return result.AsReadOnly();

				foreach (var kvp in _readyServices)
				{
					if (validTags.All(tagName => kvp.Value.Tags.Any(serviceTag => serviceTag.name == tagName)))
					{
						result.Add(kvp.Value);
					}
				}

				foreach (var kvp in _registeredServices)
				{
					if (validTags.All(tagName => kvp.Value.ServiceInfo.Tags.Any(serviceTag => serviceTag.name == tagName)) && !result.Contains(kvp.Value.ServiceInfo))
					{
						result.Add(kvp.Value.ServiceInfo);
					}
				}

				return result.AsReadOnly();
			}
		}

#endregion
	}
}
