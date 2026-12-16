using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using UnityEngine;
using UnityEngine.SceneManagement;

#if SERVICEKIT_UNITASK
using Cysharp.Threading.Tasks;
#else
using System.Threading.Tasks;
#endif

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// Core service-locator surface: registration, readiness, retrieval (sync and async), injection and
	/// resolution status. This is the slice the injection engine and most consumers actually depend on;
	/// an alternative locator that only needs dependency injection can implement just this facet.
	/// </summary>
	public interface IServiceLocator
	{
		// Phase 1: Registration (service not available yet) - Generic
		void RegisterService<T>(T service, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterService<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterServiceWithCircularExemption<T>(T service, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterServiceWithCircularExemption<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class;

		// Phase 1: Registration (service not available yet) - Non-Generic
		void RegisterService(Type serviceType, object service, [CallerMemberName] string registeredBy = null);
		void RegisterService(Type serviceType, object service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null);
		void RegisterServiceWithCircularExemption(Type serviceType, object service, [CallerMemberName] string registeredBy = null);
		void RegisterServiceWithCircularExemption(Type serviceType, object service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null);

		// Phase 3: Ready (service becomes available)
		void ReadyService<T>() where T : class;
		void ReadyService(Type serviceType);

		// Convenience methods for simple services
		void RegisterAndReadyService<T>(T service, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterAndReadyService<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterAndReadyServiceWithCircularExemption<T>(T service, [CallerMemberName] string registeredBy = null) where T : class;
		void RegisterAndReadyServiceWithCircularExemption<T>(T service, ServiceTag[] tags, [CallerMemberName] string registeredBy = null) where T : class;

		// Status checks
		bool IsServiceRegistered<T>() where T : class;
		bool IsServiceRegistered(Type serviceType);
		bool IsServiceReady<T>() where T : class;
		bool IsServiceReady(Type serviceType);
		ServiceResolutionStatus TryResolveService(Type serviceType, out object service);

		// Service retrieval (only returns ready services)
		void UnregisterService<T>() where T : class;
		void UnregisterService(Type serviceType);
		T GetService<T>() where T : class;
		object GetService(Type serviceType);
		bool TryGetService<T>(out T service) where T : class;
		bool TryGetService(Type serviceType, out object service);
#if SERVICEKIT_UNITASK
		UniTask<T> GetServiceAsync<T>(CancellationToken cancellationToken = default) where T : class;
		UniTask<object> GetServiceAsync(Type serviceType, CancellationToken cancellationToken = default);
#else
		Task<T> GetServiceAsync<T>(CancellationToken cancellationToken = default) where T : class;
		Task<object> GetServiceAsync(Type serviceType, CancellationToken cancellationToken = default);
#endif

		// Injection
		[Obsolete("Use Inject(target) or the InjectAsync(target, token) extension method instead.")]
		IServiceInjectionBuilder InjectServicesAsync(object target);
		IServiceInjectionBuilder Inject(object target);
		void ClearServices();

		// Fluent registration API
		IServiceRegistrationBuilder Register<T>(T service, [CallerMemberName] string registeredBy = null) where T : class;
		IServiceRegistrationBuilder Register(object service, [CallerMemberName] string registeredBy = null);
	}

	/// <summary>
	/// Tag assignment and tag-based queries. Optional facet - a locator that does not use service tags
	/// need not provide these to satisfy the core <see cref="IServiceLocator"/>.
	/// </summary>
	public interface IServiceTagRegistry
	{
		void AddTagsToService<T>(params ServiceTag[] tags) where T : class;
		void AddTagsToService(Type serviceType, params ServiceTag[] tags);
		void RemoveTagsFromService<T>(params string[] tags) where T : class;
		void RemoveTagsFromService(Type serviceType, params string[] tags);
		IReadOnlyList<string> GetServiceTags<T>() where T : class;
		IReadOnlyList<string> GetServiceTags(Type serviceType);
		IReadOnlyList<ServiceInfo> GetServicesWithTag(string tag);
		IReadOnlyList<ServiceInfo> GetServicesWithAnyTag(params string[] tags);
		IReadOnlyList<ServiceInfo> GetServicesWithAllTags(params string[] tags);
	}

	/// <summary>
	/// Scene-scoped lifecycle: enumerate services by scene and clean them up when scenes unload.
	/// Optional facet, separate from the core locator so a non-scene-aware locator can skip it.
	/// </summary>
	public interface IServiceSceneManager
	{
		IReadOnlyList<ServiceInfo> GetServicesInScene(string sceneName);
		IReadOnlyList<ServiceInfo> GetDontDestroyOnLoadServices();
		void UnregisterServicesFromScene(Scene scene);
		void CleanupDestroyedServices();
	}

	/// <summary>
	/// Inspection and diagnostics: enumerate everything, report a service's status, and query
	/// circular-dependency state. Optional facet used by tooling and the editor window.
	/// </summary>
	public interface IServiceDiagnostics
	{
		bool IsServiceCircularDependencyExempt<T>() where T : class;
		bool IsServiceCircularDependencyExempt(Type serviceType);
		bool HasCircularDependencyError<T>() where T : class;
		bool HasCircularDependencyError(Type serviceType);
		string GetServiceStatus<T>() where T : class;
		string GetServiceStatus(Type serviceType);
		IReadOnlyList<ServiceInfo> GetAllServices();
	}

	/// <summary>
	/// Instance-aware registration: ready, unregister or query a service type only on behalf of the exact
	/// instance that registered it. Lets a provider tear itself down without removing a newer provider of
	/// the same type (for example when a scene is reloaded). Optional facet: <see cref="ServiceKitLocator"/>
	/// implements it, and <see cref="ServiceKitBehaviour"/> uses it when the locator provides it, falling
	/// back to the type-only calls otherwise.
	/// </summary>
	public interface IServiceInstanceRegistry
	{
		/// <summary>True if <paramref name="instance"/> holds the registration for <paramref name="serviceType"/>, ready or not.</summary>
		bool IsRegisteredInstance(Type serviceType, object instance);

		/// <summary>Readies <paramref name="serviceType"/> if <paramref name="instance"/> holds its registration. Returns false and changes nothing otherwise.</summary>
		bool ReadyServiceInstance(Type serviceType, object instance);

		/// <summary>Unregisters <paramref name="serviceType"/> if <paramref name="instance"/> holds its registration. Returns true if it was removed.</summary>
		bool UnregisterServiceInstance(Type serviceType, object instance);
	}

	/// <summary>
	/// Owned registrations: ties an instance's registration of a type to an owner, a scene or a MonoBehaviour.
	/// When the owner goes (the scene unloads, or the MonoBehaviour is destroyed) the registration is removed,
	/// its waiters fail with <see cref="ServiceUnregisteredException"/>, and the service is disposed if it is
	/// <see cref="IDisposable"/> and provides no other type. Use it for plain C# services that belong to one
	/// scene, such as a minigame's; a plain C# service without an owner stays registered until it is
	/// unregistered. Optional facet: <see cref="ServiceKitLocator"/> implements it, and the fluent
	/// <c>OwnedBy</c> calls use it. Call from the main thread.
	/// </summary>
	public interface IServiceOwnerRegistry
	{
		/// <summary>
		/// Makes <paramref name="owner"/> the owner of <paramref name="instance"/>'s registration of
		/// <paramref name="serviceType"/>, replacing any previous owner. Returns false and changes nothing if
		/// <paramref name="instance"/> does not hold that registration.
		/// </summary>
		bool SetServiceOwner(Type serviceType, object instance, Scene owner);

		/// <summary>
		/// Makes <paramref name="owner"/> the owner of <paramref name="instance"/>'s registration of
		/// <paramref name="serviceType"/>, replacing any previous owner. Returns false and changes nothing if
		/// <paramref name="instance"/> does not hold that registration.
		/// </summary>
		bool SetServiceOwner(Type serviceType, object instance, MonoBehaviour owner);
	}

	/// <summary>
	/// Notifications as services come and go, so long-lived code (a hub) can pick up a scene's services and drop
	/// its references when they leave with the scene. Optional facet: <see cref="ServiceKitLocator"/> implements it.
	///
	/// Rules:
	/// <list type="bullet">
	/// <item>Handlers run on the thread that made the change (normally the main thread), after the locator has
	/// released its lock and after waiters have been released or failed.</item>
	/// <item>Handlers may call back into the locator, including registering and unregistering. Events caused by
	/// a handler's own changes are raised before that handler returns.</item>
	/// <item>A handler that throws is logged; the other handlers still run and the change stands.</item>
	/// <item>One event per service type: a service registered as two types raises two.</item>
	/// <item><see cref="ServiceUnregistered"/> is raised for every removal: UnregisterService, a scene unloading, an
	/// owner going, CleanupDestroyedServices and ClearServices (also when the locator is destroyed). An owned
	/// service is disposed after its handlers have run.</item>
	/// <item>Unsubscribe when the subscriber goes, for example in OnDestroy.</item>
	/// </list>
	/// </summary>
	public interface IServiceLifecycleEvents
	{
		/// <summary>Raised after a service type is registered. It is not ready yet.</summary>
		event Action<ServiceInfo> ServiceRegistered;

		/// <summary>Raised after a registered service type becomes ready, so it can be resolved.</summary>
		event Action<ServiceInfo> ServiceReady;

		/// <summary>Raised after a service type is unregistered, whatever the cause.</summary>
		event Action<ServiceInfo> ServiceUnregistered;
	}

	/// <summary>
	/// The full ServiceKit locator surface, composed from the core locator plus the tag, scene and
	/// diagnostics facets. Existing code keeps depending on this unchanged; new code (and alternative
	/// locator implementations) can instead depend on only the facet(s) they need.
	/// </summary>
	public interface IServiceKitLocator : IServiceLocator, IServiceTagRegistry, IServiceSceneManager, IServiceDiagnostics
	{
	}
}
