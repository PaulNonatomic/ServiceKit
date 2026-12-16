using System;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

#if SERVICEKIT_UNITASK
using Cysharp.Threading.Tasks;
#endif

namespace Nonatomic.ServiceKit
{
	/// <summary>
	/// An optional locator for one scope's services, such as a minigame scene's, under a longer-lived
	/// <see cref="Parent"/>, such as the session's. Services register here exactly as with any locator. Lookups
	/// (GetService, TryGetService, IsServiceRegistered, IsServiceReady, TryResolveService, GetServiceAsync, and so
	/// injection) answer from this locator when it holds the type and from the parent chain otherwise. The parent
	/// never sees this locator's services, so nothing longer-lived can come to depend on them. Registration,
	/// readiness, owners and scene clean-up work as in <see cref="ServiceKitLocator"/>.
	/// </summary>
	[CreateAssetMenu(fileName = "ScopedServiceKit", menuName = "ServiceKit/Scoped ServiceKitLocator")]
	public sealed class ScopedServiceKitLocator : ServiceKitLocator
	{
		/// <summary>
		/// The longer-lived locator to look in for services this one does not hold. Required: a lookup that needs
		/// it throws if it is missing or if the chain of parents loops back.
		/// </summary>
		[field: SerializeField] public ServiceKitLocator Parent { get; set; }

		private const int MaxParentDepth = 64;

		private protected override ServiceKitLocator LocatorFor(Type serviceType)
		{
			return IsRegisteredHere(serviceType) ? this : RequireParent();
		}

#if SERVICEKIT_UNITASK
		private protected override async UniTask<object> WaitForServiceAsync(Type serviceType, CancellationToken cancellationToken)
#else
		private protected override async Task<object> WaitForServiceAsync(Type serviceType, CancellationToken cancellationToken)
#endif
		{
			if (IsRegisteredHere(serviceType))
			{
				return await base.WaitForServiceAsync(serviceType, cancellationToken);
			}

			var parent = RequireParent();
			if (parent.IsServiceRegistered(serviceType))
			{
				return await parent.GetServiceAsync(serviceType, cancellationToken);
			}

			return await WaitHereAndInParentAsync(parent, serviceType, cancellationToken);
		}

		/// <summary>
		/// Registered nowhere yet: waits here and in the parent at once. Whichever registers the service first
		/// answers, and the other wait is cancelled, so neither locator is left holding a waiter.
		/// </summary>
		private async Task<object> WaitHereAndInParentAsync(ServiceKitLocator parent, Type serviceType, CancellationToken cancellationToken)
		{
			// The default timeout applies to the wait as a whole; each side waits on the shared token.
			using var defaultTimeout = StartDefaultTimeout(cancellationToken, out var timeoutSeconds);
			using var waitForEither = CancellationTokenSource.CreateLinkedTokenSource(
				cancellationToken,
				defaultTimeout?.Token ?? CancellationToken.None);

			var here = AsTask(base.WaitForServiceAsync(serviceType, waitForEither.Token));
			var inherited = AsTask(parent.GetServiceAsync(serviceType, waitForEither.Token));

			var first = await Task.WhenAny(here, inherited);
			waitForEither.Cancel();
			ObserveFailure(first == here ? inherited : here);

			try
			{
				return await first;
			}
			catch (OperationCanceledException) when (defaultTimeout != null && defaultTimeout.IsCancellationRequested)
			{
				throw new TimeoutException(BuildWaitTimeoutMessage(serviceType, timeoutSeconds));
			}
		}

		private ServiceKitLocator RequireParent()
		{
			if (Parent == null)
			{
				throw new InvalidOperationException(
					$"Scoped locator '{name}' has no Parent, so it cannot look up services it does not hold. " +
					"Set its Parent to a longer-lived locator, such as the session's.");
			}

			// Walked on every lookup that reaches the parent, so it allocates nothing. A loop through this locator is
			// caught at once; a loop further up is caught by the depth limit.
			var depth = 0;
			for (var current = Parent; current != null; current = (current as ScopedServiceKitLocator)?.Parent)
			{
				if (ReferenceEquals(current, this) || ++depth > MaxParentDepth)
				{
					throw new InvalidOperationException(
						$"Scoped locator '{name}' has a Parent chain that loops back on itself. " +
						"Each Parent must be a longer-lived locator.");
				}
			}

			return Parent;
		}

#if SERVICEKIT_UNITASK
		private static Task<object> AsTask(UniTask<object> wait) => wait.AsTask();
#else
		private static Task<object> AsTask(Task<object> wait) => wait;
#endif

		// The losing wait was cancelled on purpose; observe any other failure so it is not reported as unobserved.
		private static void ObserveFailure(Task wait)
		{
			wait.ContinueWith(task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
		}
	}
}
