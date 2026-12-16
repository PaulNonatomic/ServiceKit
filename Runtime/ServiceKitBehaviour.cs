using System;
using System.Reflection;
using System.Threading;
using UnityEngine;

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// Base class for services that can be registered with ServiceKit.
	/// Use the [Service] attribute to specify what types this service registers as.
	/// A type has one provider at a time. For an object that only uses services and has several live
	/// instances (for example one per player), derive from <see cref="ServiceKitConsumer"/> instead.
	///
	/// Examples:
	/// [Service(typeof(IMyService))]                  // Single interface
	/// [Service(typeof(IFoo), typeof(IBar))]          // Multiple interfaces
	/// [Service]                                       // Concrete type (no attribute needed)
	/// public class MyService : ServiceKitBehaviour { }
	/// </summary>
	public abstract class ServiceKitBehaviour : ServiceKitConsumer
	{
		private Type[] _cachedServiceTypes;
		private bool _isCircularDependencyExempt;
		private int _registrationGuard;
		private bool _registrationRejected;

		protected bool IsServiceRegistered { get; private set; }
		protected bool IsServiceReady { get; private set; }

		/// <summary>
		/// The types this service is registered as.
		/// Determined by the [Service] attribute, or falls back to the concrete type.
		/// </summary>
		protected Type[] ServiceTypes
		{
			get
			{
				if (_cachedServiceTypes != null) return _cachedServiceTypes;

				var attribute = GetType().GetCustomAttribute<ServiceAttribute>();
				if (attribute == null || attribute.ServiceTypes.Length == 0)
				{
					// No attribute or empty types - use concrete class type
					_cachedServiceTypes = new[] { GetType() };
					_isCircularDependencyExempt = false;
				}
				else
				{
					_cachedServiceTypes = attribute.ServiceTypes;
					_isCircularDependencyExempt = attribute.CircularDependencyExempt;
				}

				return _cachedServiceTypes;
			}
		}

		private protected override void OnLocatorOverridden()
		{
			// If Awake already ran but registration was skipped due to a missing locator, register now.
			if (!IsServiceRegistered && Locator != null)
			{
				RegisterServiceWithLocator();
			}
		}

		private protected override bool BeforeInjection()
		{
			RegisterServiceWithLocator();

			// Another live instance already provides this service (an error has been logged). Don't
			// inject or initialise a duplicate that the locator will never hand out.
			return !_registrationRejected;
		}

		private protected override void OnInitializationCompleted()
		{
			MarkServiceAsReady();
		}

		private protected override void OnInitializationFailed()
		{
			// Withdraw the registration: this service will never become ready, and leaving it registered
			// would make every dependent wait out its full timeout and then report its own timeout, hiding
			// this root cause. Unregistering faults their waits at once.
			if (IsObjectDestroyed()) return;

			UnregisterServiceFromLocator();
		}

		protected virtual void OnDestroy()
		{
			UnregisterServiceFromLocator();
		}

		protected virtual void RegisterServiceWithLocator()
		{
			if (IsServiceLocatorMissing()) return;
			if (IsServiceRegistered) return;

			// Prevent concurrent double-registration (e.g., Awake + UseLocator racing)
			if (Interlocked.CompareExchange(ref _registrationGuard, 1, 0) != 0) return;

			ValidateServiceTypeImplementations();
			RegisterInstanceWithLocator();
			LogRegistrationIfDebugEnabled();
		}

		private void ValidateServiceTypeImplementations()
		{
			foreach (var serviceType in ServiceTypes)
			{
				if (!serviceType.IsInstanceOfType(this))
				{
					var errorMessage = BuildInterfaceNotImplementedMessage(GetType(), serviceType);
					LogAndThrowError(errorMessage);
				}
			}
		}

		private void RegisterInstanceWithLocator()
		{
			_registrationRejected = false;
			var locator = Locator;
			var registeredCount = 0;

			try
			{
				foreach (var serviceType in ServiceTypes)
				{
					if (_isCircularDependencyExempt)
					{
						locator.RegisterServiceWithCircularExemption(serviceType, this);
					}
					else
					{
						locator.RegisterService(serviceType, this);
					}

					registeredCount++;
				}
			}
			catch (ServiceAlreadyRegisteredException exception)
			{
				// Another live instance provides one of this service's types. Roll back the types this
				// instance did register, so it doesn't half-provide the service, and stay unregistered.
				var serviceTypes = ServiceTypes;
				for (var i = 0; i < registeredCount; i++)
				{
					RemoveTypeFromLocator(locator, serviceTypes[i]);
				}

				_registrationRejected = true;
				Interlocked.Exchange(ref _registrationGuard, 0);

				Debug.LogError($"[ServiceKit] {GetType().Name} on '{name}' was not registered. {exception.Message} " +
					$"An object with several live instances that only uses services should derive from {nameof(ServiceKitConsumer)}.", this);
				return;
			}

			MarkAsRegistered();
		}

		private void MarkAsRegistered()
		{
			IsServiceRegistered = true;
		}

		private void LogRegistrationIfDebugEnabled()
		{
			if (!IsDebugLoggingEnabled()) return;

			Debug.Log($"[{GetType().Name}] Service registered (not ready yet)");
		}

		protected virtual void MarkServiceAsReady()
		{
			if (IsServiceLocatorMissing()) return;
			if (!IsServiceRegistered) return;

			NotifyLocatorServiceIsReady();
			LogReadyStatusIfDebugEnabled();
		}

		private void NotifyLocatorServiceIsReady()
		{
			var locator = Locator;
			var instanceRegistry = locator as IServiceInstanceRegistry;

			foreach (var serviceType in ServiceTypes)
			{
				if (instanceRegistry != null)
				{
					// Only ready the registration this instance owns.
					instanceRegistry.ReadyServiceInstance(serviceType, this);
				}
				else
				{
					locator.ReadyService(serviceType);
				}
			}

			MarkAsReady();
		}

		private void MarkAsReady()
		{
			IsServiceReady = true;
		}

		private void LogReadyStatusIfDebugEnabled()
		{
			if (!IsDebugLoggingEnabled()) return;

			Debug.Log($"[{GetType().Name}] Service is now READY!");
		}

		protected virtual void UnregisterServiceFromLocator()
		{
			if (IsServiceLocatorMissing()) return;

			// A rejected duplicate never held a registration; removing by type here could remove the
			// live provider on a locator without instance checks.
			if (_registrationRejected) return;

			ResetServiceRegistrationState();
			RemoveFromServiceLocator();
		}

		private void ResetServiceRegistrationState()
		{
			MarkAsUnregistered();
			MarkAsNotReady();

			// Reset the double-registration guard so a later UseLocator()/re-registration can run again
			// (e.g. a pooled object revived after OnDestroy unregistered it). Without this the guard stays
			// latched at 1 and the re-registration UseLocator() promises is silently skipped.
			Interlocked.Exchange(ref _registrationGuard, 0);
		}

		private void MarkAsUnregistered()
		{
			IsServiceRegistered = false;
		}

		private void MarkAsNotReady()
		{
			IsServiceReady = false;
		}

		private void RemoveFromServiceLocator()
		{
			var locator = Locator;
			foreach (var serviceType in ServiceTypes)
			{
				RemoveTypeFromLocator(locator, serviceType);
			}
		}

		private void RemoveTypeFromLocator(IServiceLocator locator, Type serviceType)
		{
			if (locator is IServiceInstanceRegistry instanceRegistry)
			{
				// Only remove the registration this instance owns, so destroying an old provider (for
				// example during a scene reload) can't remove the newer provider that replaced it.
				instanceRegistry.UnregisterServiceInstance(serviceType, this);
			}
			else
			{
				locator.UnregisterService(serviceType);
			}
		}

		private void LogAndThrowError(string errorMessage)
		{
			Debug.LogError($"[ServiceKit] {errorMessage}", this);
			throw new InvalidOperationException(errorMessage);
		}

		private static string GetImplementedInterfaceNames(Type type)
		{
			var interfaces = type.GetInterfaces();
			if (interfaces.Length == 0) return string.Empty;

			var stringBuilder = ServiceKitObjectPool.RentStringBuilder();
			try
			{
				for (int i = 0; i < interfaces.Length; i++)
				{
					if (i > 0) stringBuilder.Append(", ");
					stringBuilder.Append(interfaces[i].Name);
				}

				return stringBuilder.ToString();
			}
			finally
			{
				ServiceKitObjectPool.ReturnStringBuilder(stringBuilder);
			}
		}

		private static string BuildInterfaceNotImplementedMessage(Type implementationType, Type serviceType)
		{
			var implementedInterfaces = GetImplementedInterfaceNames(implementationType);
			var sb = ServiceKitObjectPool.RentStringBuilder();
			try
			{
				sb.Append("Failed to register service for '");
				sb.Append(implementationType.Name);
				sb.Append("' as '");
				sb.Append(serviceType.Name);
				sb.Append("'. This typically means '");
				sb.Append(implementationType.Name);
				sb.Append("' does not implement '");
				sb.Append(serviceType.Name);
				sb.Append("'. Current class '");
				sb.Append(implementationType.Name);
				sb.Append("' implements: [");
				sb.Append(implementedInterfaces);
				sb.Append("]. Please ensure '");
				sb.Append(implementationType.Name);
				sb.Append("' properly implements '");
				sb.Append(serviceType.Name);
				sb.Append("'.");
				return sb.ToString();
			}
			finally
			{
				ServiceKitObjectPool.ReturnStringBuilder(sb);
			}
		}
	}
}
