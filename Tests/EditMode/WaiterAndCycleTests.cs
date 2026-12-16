using System.Threading;
using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// Waiters are failed only when a registration is really removed, and a circular dependency cancels every
	/// in-flight injection of the types in the cycle, not just the last one started per type.
	/// </summary>
	[TestFixture]
	public class WaiterAndCycleTests
	{
		public interface ILateService { }
		public class LateService : ILateService { }

		private ServiceKitLocator _locator;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
		}

		[TearDown]
		public void TearDown()
		{
			if (_locator == null) return;

			_locator.ClearServices();
			Object.DestroyImmediate(_locator);
			_locator = null;
		}

		[Test]
		public async Task UnregisteringATypeThatWasNeverRegistered_LeavesItsWaitersWaiting()
		{
			var wait = _locator.GetServiceAsync<ILateService>();

			_locator.UnregisterService<ILateService>();

			// Give a wrongly faulted wait time to complete before the service arrives.
			await Task.Delay(50);
			Assert.IsFalse(wait.GetAwaiter().IsCompleted, "The wait must still be pending: nothing was removed");

			var service = new LateService();
			_locator.RegisterAndReadyService<ILateService>(service);

			// Catch here: ServiceUnregisteredException is an OperationCanceledException, and an async test that
			// ends cancelled is not reported as a failure.
			ILateService resolved = null;
			try
			{
				resolved = await wait;
			}
			catch (ServiceUnregisteredException)
			{
				Assert.Fail("Unregistering a type that was never registered must not fail its waiters");
			}

			Assert.AreSame(service, resolved);
		}

		[Test]
		public void CircularChain_CancelsEveryInjectionOfAType()
		{
			var graph = _locator.DependencyGraph;
			using var first = new CancellationTokenSource();
			using var second = new CancellationTokenSource();
			graph.RegisterResolving(typeof(ILateService), first);
			graph.RegisterResolving(typeof(ILateService), second);

			graph.CancelCircularChain(new[] { typeof(ILateService) });

			Assert.IsTrue(first.IsCancellationRequested, "The first injection of the type must be cancelled too");
			Assert.IsTrue(second.IsCancellationRequested);
		}

		[Test]
		public void FinishedInjection_DoesNotStopAnotherOfTheSameTypeBeingCancelled()
		{
			var graph = _locator.DependencyGraph;
			using var finished = new CancellationTokenSource();
			using var stillRunning = new CancellationTokenSource();
			graph.RegisterResolving(typeof(ILateService), stillRunning);
			graph.RegisterResolving(typeof(ILateService), finished);
			graph.UnregisterResolving(typeof(ILateService), finished);

			graph.CancelCircularChain(new[] { typeof(ILateService) });

			Assert.IsTrue(stillRunning.IsCancellationRequested);
			Assert.IsFalse(finished.IsCancellationRequested);
		}
	}
}
