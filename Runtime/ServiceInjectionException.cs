using System;
using UnityEngine;

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// Why a dependency injection attempt ended. Used to choose how the failure is
	/// surfaced (error / warning / silent) and to word the message accurately.
	/// </summary>
	public enum ServiceInjectionFailureKind
	{
		/// <summary>A required service never became available within the timeout.</summary>
		Timeout,

		/// <summary>The caller's cancellation token fired (a deliberate cancellation on a non-Unity target).</summary>
		CallerCanceled,

		/// <summary>An awaited service was unregistered before it became available (e.g. its provider was destroyed during a scene change). Target is still alive.</summary>
		ServiceUnregistered,

		/// <summary>The injection target itself was destroyed mid-injection (e.g. a scene change). Expected teardown.</summary>
		TargetDestroyed
	}

	public class ServiceInjectionException : Exception
	{
		public ServiceInjectionException(string message) : base(message)
		{
		}

		public ServiceInjectionException(string message, Exception innerException) : base(message, innerException)
		{
		}
	}

	/// <summary>
	/// Faults a pending service awaiter when its service is unregistered (directly, via scene
	/// unload, or on <c>ClearServices</c>) before it became available. Subclasses
	/// <see cref="OperationCanceledException"/> so existing <c>catch</c> clauses keep working, while
	/// letting the injection builder positively identify "service unregistered" rather than infer it
	/// from the absence of a timeout.
	/// </summary>
	public class ServiceUnregisteredException : OperationCanceledException
	{
		public ServiceUnregisteredException(Type serviceType)
			: base($"Service '{serviceType?.Name ?? "unknown"}' was unregistered before injection completed.")
		{
			ServiceType = serviceType;
		}

		public Type ServiceType { get; }
	}

	/// <summary>
	/// Thrown when a service type is registered while a different, live instance already holds it.
	/// A type has one provider at a time: unregister the existing instance first (for example, fully
	/// unload the scene that provides it before loading another copy). Re-registering the same instance
	/// is allowed, and a destroyed holder is replaced automatically.
	/// </summary>
	public class ServiceAlreadyRegisteredException : InvalidOperationException
	{
		public ServiceAlreadyRegisteredException(Type serviceType, object existingService, object newService, bool existingIsReady)
			: base($"Cannot register '{newService?.GetType().Name ?? "null"}' as '{serviceType?.Name ?? "unknown"}': " +
				$"'{existingService?.GetType().Name ?? "null"}' is already registered for it ({(existingIsReady ? "ready" : "not ready yet")}). " +
				"A service type has one provider at a time; unregister the existing one first.")
		{
			ServiceType = serviceType;
			ExistingService = existingService;
			NewService = newService;
		}

		public Type ServiceType { get; }
		public object ExistingService { get; }
		public object NewService { get; }
	}

	/// <summary>
	/// Thrown when injection is cancelled or times out. Subclasses <see cref="TimeoutException"/>
	/// for backwards compatibility (existing <c>catch (TimeoutException)</c> still works) while
	/// carrying a <see cref="Kind"/> so handlers can route severity correctly.
	/// </summary>
	public class ServiceInjectionTimeoutException : TimeoutException
	{
		public ServiceInjectionTimeoutException(string message, ServiceInjectionFailureKind kind) : base(message)
		{
			Kind = kind;
		}

		public ServiceInjectionFailureKind Kind { get; }
	}

	/// <summary>
	/// Severity-aware logging for injection failures, shared by the builder's default handler
	/// and <c>ServiceKitBehaviour.HandleDependencyInjectionFailure</c> so both route the same way:
	/// a destroyed target is silent (expected teardown), a vanished service is a warning, and
	/// everything else is an error. The <paramref name="context"/> object makes the console entry
	/// select the offending GameObject when clicked.
	/// </summary>
	public static class ServiceInjectionLog
	{
		public static void Report(Exception exception, UnityEngine.Object context)
		{
			var message = $"Failed to inject required services: {exception.Message}";

			switch ((exception as ServiceInjectionTimeoutException)?.Kind)
			{
				case ServiceInjectionFailureKind.TargetDestroyed:
					// The target is gone; the failed injection is moot. Stay silent.
					return;
				case ServiceInjectionFailureKind.ServiceUnregistered:
					Debug.LogWarning(message, context);
					return;
				default:
					Debug.LogError(message, context);
					return;
			}
		}
	}
}
