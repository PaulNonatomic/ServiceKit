using System;
using System.Threading;
using UnityEngine;

#if SERVICEKIT_UNITASK
using Cysharp.Threading.Tasks;
#else
using System.Threading.Tasks;
#endif

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// Base class for MonoBehaviours that use services but do not provide one, such as a prefab with one
	/// instance per player. In <c>Awake</c> it injects every <see cref="InjectServiceAttribute"/> field (with the
	/// default timeout, cancelled when the object is destroyed, failures reported against this object), then runs
	/// <see cref="InitializeServiceAsync"/> and <see cref="InitializeService"/>. It never registers itself, so any
	/// number of instances can run side by side.
	///
	/// <see cref="ServiceKitBehaviour"/> builds on this class and also registers the object as a service, which
	/// allows one live instance per service type.
	/// </summary>
	public abstract class ServiceKitConsumer : MonoBehaviour
	{
		[SerializeField] public ServiceKitLocator ServiceKitLocator;

		/// <summary>
		/// Returns the active service locator. Uses the override if set, otherwise falls back to the serialized field.
		/// </summary>
		protected IServiceLocator Locator => ResolveLocator();

		/// <summary>
		/// Cached destroy cancellation token to avoid MissingReferenceException.
		/// Use this for any async operations that should be cancelled when the GameObject is destroyed.
		/// </summary>
		protected CancellationToken CachedDestroyToken { get; private set; }

		private IServiceLocator _locatorOverride;

		/// <summary>
		/// Sets an override for the ServiceKitLocator. Useful for unit testing with mocks. Call it before
		/// <c>Awake</c> runs (for example on an inactive GameObject), or straight after <c>AddComponent</c>: a
		/// locator supplied in the same frame is still used for registration, injection and initialisation. With
		/// no locator by then, <c>Awake</c> logs an error and the object is not set up.
		/// </summary>
		/// <param name="locator">The IServiceLocator to use (can be a mock or a custom implementation)</param>
		public void UseLocator(IServiceLocator locator)
		{
			_locatorOverride = locator;
			OnLocatorOverridden();
		}

		/// <summary>
		/// Resolves the active service locator. Override this to supply a locator from a custom source
		/// (e.g. a global registry, a parent component, or an addressable) instead of the serialized
		/// field - the serialized field cannot be typed as the interface, so this is the extension point
		/// for alternative locators. It returns the core <see cref="IServiceLocator"/>, so a custom
		/// implementation only needs that facet, not the full <see cref="IServiceKitLocator"/>. Defaults
		/// to the UseLocator() override if set, otherwise the serialized ServiceKitLocator field.
		/// </summary>
		protected virtual IServiceLocator ResolveLocator() => _locatorOverride ?? ServiceKitLocator;

		protected virtual async void Awake()
		{
			if (IsObjectDestroyed()) return;

			CacheDestroyToken();

			// Optional async step: a subclass can source its locator asynchronously here (e.g. load it via
			// Addressables). The default no-op completes synchronously, so behaviours that don't override it
			// still register and inject within this same Awake call.
			await PrepareLocatorAsync();
			if (IsObjectDestroyed()) return;

			if (!await HasLocatorOrReportMissing()) return;
			if (!BeforeInjection()) return;

			await PerformInitializationSequence();
		}

		/// <summary>
		/// Optional asynchronous step run during Awake, before registration and injection. Override it to source
		/// the locator from an async origin (e.g. load a <see cref="ServiceKitLocator"/> via Addressables) and
		/// have <see cref="ResolveLocator"/> return it. The default returns immediately.
		/// </summary>
#if SERVICEKIT_UNITASK
		protected virtual UniTask PrepareLocatorAsync() => UniTask.CompletedTask;
#else
		protected virtual Task PrepareLocatorAsync() => Task.CompletedTask;
#endif

#if SERVICEKIT_UNITASK
		protected virtual async UniTask InjectDependenciesAsync()
#else
		protected virtual async Task InjectDependenciesAsync()
#endif
		{
			if (IsServiceLocatorMissing()) return;

			LogWaitingForDependenciesIfDebugEnabled();
			await PerformDependencyInjection();
			LogDependenciesInjectedIfDebugEnabled();
		}

		/// <summary>
		/// Override this to perform initialization after dependencies are injected
		/// (and, for a <see cref="ServiceKitBehaviour"/>, before the service becomes ready)
		/// </summary>
#if SERVICEKIT_UNITASK
		protected virtual async UniTask InitializeServiceAsync()
		{
			await UniTask.CompletedTask;
		}
#else
		protected virtual async Task InitializeServiceAsync()
		{
			await Task.CompletedTask;
		}
#endif

		/// <summary>
		/// Override this to perform initialization after dependencies are injected
		/// (and, for a <see cref="ServiceKitBehaviour"/>, before the service becomes ready)
		/// </summary>
		protected virtual void InitializeService()
		{
		}

		/// <summary>
		/// Called when service injection fails
		/// </summary>
		protected virtual void HandleDependencyInjectionFailure(Exception exception)
		{
			ServiceInjectionLog.Report(exception, this);
		}

		// Extension points for ServiceKitBehaviour. Private protected, so only this assembly can override them.

		private protected virtual void OnLocatorOverridden()
		{
		}

		/// <summary>Runs before injection. Returning false stops the sequence: no injection, no initialisation.</summary>
		private protected virtual bool BeforeInjection()
		{
			return true;
		}

		/// <summary>Runs when injection or initialisation failed (not when the object was destroyed).</summary>
		private protected virtual void OnInitializationFailed()
		{
		}

		/// <summary>Runs once injection and initialisation have completed on a live object.</summary>
		private protected virtual void OnInitializationCompleted()
		{
		}

		private protected bool IsObjectDestroyed()
		{
			return !this || !gameObject;
		}

		/// <summary>
		/// True when there is no locator. Silent: Awake reports a missing locator once, as an error.
		/// </summary>
		private protected bool IsServiceLocatorMissing()
		{
			return Locator == null;
		}

		private protected static bool IsDebugLoggingEnabled()
		{
			return ServiceKitSettings.Instance.DebugLogging;
		}

		private void CacheDestroyToken()
		{
			CachedDestroyToken = destroyCancellationToken;
		}

		// AddComponent runs Awake before the caller can assign a locator, so a locator assigned straight afterwards
		// (the field, or UseLocator) still counts. Without one by then, this object can never be injected or
		// registered: report it as an error, rather than leave its dependents to wait out their timeout.
#if SERVICEKIT_UNITASK
		private async UniTask<bool> HasLocatorOrReportMissing()
#else
		private async Task<bool> HasLocatorOrReportMissing()
#endif
		{
			if (Locator != null) return true;

#if SERVICEKIT_UNITASK
			await UniTask.Yield();
#else
			await Task.Yield();
#endif
			if (IsObjectDestroyed()) return false;
			if (Locator != null) return true;

			ReportMissingLocator();
			return false;
		}

		private void ReportMissingLocator()
		{
			if (!Application.isPlaying) return;

			Debug.LogError($"[ServiceKit] {GetType().Name} on '{name}' has no ServiceKitLocator, so it was not " +
				"registered, injected or initialised, and anything waiting for it will time out. Assign its " +
				"ServiceKitLocator field, or call UseLocator() straight after AddComponent.", this);
		}

#if SERVICEKIT_UNITASK
		private async UniTask PerformInitializationSequence()
#else
		private async Task PerformInitializationSequence()
#endif
		{
			try
			{
				await InjectDependenciesAsync();
			}
			catch (Exception)
			{
				// Dependency injection failed. HandleDependencyInjectionFailure has already been invoked via the
				// injection builder's error handler. Stop here so the failure does not surface as an unhandled
				// async-void exception and initialisation never runs with unsatisfied dependencies.
				OnInitializationFailed();
				return;
			}

			try
			{
				await InitializeServiceAsync();

				// The object (or its scene) may have been destroyed while the async initialisation ran.
				if (IsObjectDestroyed()) return;

				InitializeService();
			}
			catch (OperationCanceledException) when (IsObjectDestroyed() || CachedDestroyToken.IsCancellationRequested)
			{
				// Initialisation was cancelled because this object is being destroyed: expected teardown.
				return;
			}
			catch (Exception exception)
			{
				Debug.LogException(exception, this);
				OnInitializationFailed();
				return;
			}

			if (IsObjectDestroyed()) return;

			OnInitializationCompleted();
		}

#if SERVICEKIT_UNITASK
		private async UniTask PerformDependencyInjection()
#else
		private async Task PerformDependencyInjection()
#endif
		{
			await Locator.Inject(this)
				.WithCancellation(CachedDestroyToken)
				.WithTimeout()
				.WithErrorHandling(HandleDependencyInjectionFailure)
				.ExecuteAsync();
		}

		private void LogWaitingForDependenciesIfDebugEnabled()
		{
			if (!IsDebugLoggingEnabled()) return;

			Debug.Log($"[{GetType().Name}] Waiting for dependencies...");
		}

		private void LogDependenciesInjectedIfDebugEnabled()
		{
			if (!IsDebugLoggingEnabled()) return;

			Debug.Log($"[{GetType().Name}] Dependencies injected!");
		}
	}
}
