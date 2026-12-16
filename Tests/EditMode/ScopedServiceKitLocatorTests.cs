using System;
using System.Threading;
using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

#if SERVICEKIT_UNITASK
using Cysharp.Threading.Tasks;
#endif

namespace Tests.EditMode
{
	/// <summary>
	/// A ScopedServiceKitLocator holds one scope's services (a minigame's) and looks up everything else in its
	/// Parent (the session). The parent never sees the scope's services.
	/// </summary>
	[TestFixture]
	public class ScopedServiceKitLocatorTests
	{
		public interface ISessionThing { }
		public interface IMinigameThing { }
		public class SessionThing : ISessionThing { }
		public class MinigameThing : IMinigameThing { }

		public class NeedsSessionAndMinigame
		{
#pragma warning disable 0649 // written by injection
			[InjectService] private ISessionThing _session;
			[InjectService] private IMinigameThing _minigame;
#pragma warning restore 0649

			public ISessionThing Session => _session;
			public IMinigameThing Minigame => _minigame;
		}

		private const int GiveUpAfterMilliseconds = 3000;

		private ServiceKitLocator _session;
		private ScopedServiceKitLocator _scope;

		// ServiceKitBehaviour and injection see a locator through IServiceLocator.
		private IServiceLocator Scope => _scope;

		[SetUp]
		public void SetUp()
		{
			_session = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_scope = ScriptableObject.CreateInstance<ScopedServiceKitLocator>();
			_scope.Parent = _session;
		}

		[TearDown]
		public void TearDown()
		{
			_scope.ClearServices();
			_session.ClearServices();
			Object.DestroyImmediate(_scope);
			Object.DestroyImmediate(_session);
		}

		[Test]
		public void ScopeReturnsItsOwnService()
		{
			var minigame = new MinigameThing();
			_scope.RegisterAndReadyService<IMinigameThing>(minigame);

			Assert.AreSame(minigame, Scope.GetService<IMinigameThing>());
		}

		[Test]
		public void ScopeFallsBackToParentForGetService()
		{
			var session = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);

			Assert.AreSame(session, Scope.GetService<ISessionThing>());
			Assert.AreSame(session, Scope.GetService(typeof(ISessionThing)));
		}

		[Test]
		public void ScopeFallsBackToParentForTryGetService()
		{
			var session = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);

			Assert.IsTrue(Scope.TryGetService<ISessionThing>(out var found));
			Assert.AreSame(session, found);
		}

		[Test]
		public void ScopeReportsParentServicesAsRegisteredAndReady()
		{
			_session.RegisterAndReadyService<ISessionThing>(new SessionThing());

			Assert.IsTrue(Scope.IsServiceRegistered<ISessionThing>());
			Assert.IsTrue(Scope.IsServiceReady<ISessionThing>());
			Assert.AreEqual(ServiceResolutionStatus.Ready, Scope.TryResolveService(typeof(ISessionThing), out _));
		}

		[Test]
		public void LookupsThroughTheConcreteLocatorTypeAlsoFallBack()
		{
			// A field typed ServiceKitLocator holding a scoped asset must behave like the scope, not like a plain locator.
			var session = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);
			ServiceKitLocator asLocator = _scope;

			Assert.AreSame(session, asLocator.GetService<ISessionThing>());
			Assert.IsTrue(asLocator.IsServiceReady<ISessionThing>());
		}

		[Test]
		public void ParentNeverSeesScopeServices()
		{
			_scope.RegisterAndReadyService<IMinigameThing>(new MinigameThing());

			Assert.IsFalse(_session.TryGetService<IMinigameThing>(out _));
			Assert.IsFalse(_session.IsServiceRegistered<IMinigameThing>());
		}

		[Test]
		public void ScopeServiceHidesParentServiceOfTheSameTypeOnlyInsideTheScope()
		{
			var session = new SessionThing();
			var local = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);
			_scope.RegisterAndReadyService<ISessionThing>(local);

			Assert.AreSame(local, Scope.GetService<ISessionThing>());
			Assert.AreSame(session, _session.GetService<ISessionThing>());
		}

		[Test]
		public void NestedScopesLookUpTheWholeChain()
		{
			var session = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);
			var round = ScriptableObject.CreateInstance<ScopedServiceKitLocator>();
			round.Parent = _scope;

			try
			{
				Assert.AreSame(session, round.GetService<ISessionThing>());
			}
			finally
			{
				Object.DestroyImmediate(round);
			}
		}

		[Test]
		public async Task GetServiceAsyncWaitsForAServiceRegisteredLaterInTheParent()
		{
			var waiting = ToTask(Scope.GetServiceAsync<ISessionThing>());
			var session = new SessionThing();
			_session.RegisterAndReadyService<ISessionThing>(session);

			Assert.AreSame(session, await WithinTimeLimit(waiting));
		}

		[Test]
		public async Task GetServiceAsyncWaitsForAServiceRegisteredLaterInTheScope()
		{
			var waiting = ToTask(Scope.GetServiceAsync<IMinigameThing>());
			var minigame = new MinigameThing();
			_scope.RegisterAndReadyService<IMinigameThing>(minigame);

			Assert.AreSame(minigame, await WithinTimeLimit(waiting));
		}

		[Test]
		public async Task GetServiceAsyncHonoursCancellation()
		{
			using var cancellation = new CancellationTokenSource();
			var waiting = ToTask(Scope.GetServiceAsync<ISessionThing>(cancellation.Token));
			cancellation.Cancel();

			Assert.IsInstanceOf<OperationCanceledException>(await FailureWithinTimeLimit(waiting));
		}

		[Test]
		public async Task GetServiceAsyncWithoutAToken_TimesOutWhenTheServiceArrivesNowhere()
		{
			using var shortTimeout = new DefaultTimeoutOverride(0.2f);
			var waiting = ToTask(Scope.GetServiceAsync<ISessionThing>());

			Assert.IsInstanceOf<TimeoutException>(await FailureWithinTimeLimit(waiting));
		}

		[Test]
		public async Task FinishedWaits_LeaveNoWaiterInTheScopeOrTheParent()
		{
			using var cancellation = new CancellationTokenSource();
			var cancelled = ToTask(Scope.GetServiceAsync<IMinigameThing>(cancellation.Token));
			var answered = ToTask(Scope.GetServiceAsync<ISessionThing>());
			cancellation.Cancel();
			_session.RegisterAndReadyService<ISessionThing>(new SessionThing());
			await FailureWithinTimeLimit(cancelled);
			await WithinTimeLimit(answered);

			// The losing side of each wait is cancelled; give its clean-up a moment to run.
			await Task.Delay(100);

			Assert.AreEqual(0, _scope.CountWaiters(typeof(IMinigameThing)) + _session.CountWaiters(typeof(IMinigameThing)));
			Assert.AreEqual(0, _scope.CountWaiters(typeof(ISessionThing)) + _session.CountWaiters(typeof(ISessionThing)));
		}

		[Test]
		public async Task InjectionThroughTheScopeFillsScopeAndParentServices()
		{
			var session = new SessionThing();
			var minigame = new MinigameThing();
			_session.RegisterAndReadyService<ISessionThing>(session);
			_scope.RegisterAndReadyService<IMinigameThing>(minigame);
			var target = new NeedsSessionAndMinigame();

			await WithinTimeLimit(ToTask(_scope.Inject(target).WithTimeout(2f).ExecuteAsync()));

			Assert.AreSame(session, target.Session);
			Assert.AreSame(minigame, target.Minigame);
		}

		[Test]
		public void LookupWithoutAParentFailsLoudly()
		{
			_scope.Parent = null;

			var exception = Assert.Throws<InvalidOperationException>(() => Scope.TryGetService<ISessionThing>(out _));
			StringAssert.Contains("Parent", exception.Message);
		}

		[Test]
		public void LookupWithItselfAsParentFailsLoudly()
		{
			_scope.Parent = _scope;

			Assert.Throws<InvalidOperationException>(() => Scope.TryGetService<ISessionThing>(out _));
		}

		[Test]
		public void LookupWithAParentChainThatLoopsBackFailsLoudly()
		{
			var other = ScriptableObject.CreateInstance<ScopedServiceKitLocator>();
			other.Parent = _scope;
			_scope.Parent = other;

			try
			{
				Assert.Throws<InvalidOperationException>(() => Scope.TryGetService<ISessionThing>(out _));
			}
			finally
			{
				Object.DestroyImmediate(other);
			}
		}

#if SERVICEKIT_UNITASK
		private static Task<T> ToTask<T>(UniTask<T> wait) => wait.AsTask();
		private static Task ToTask(UniTask wait) => wait.AsTask();
#else
		private static Task<T> ToTask<T>(Task<T> wait) => wait;
		private static Task ToTask(Task wait) => wait;
#endif

		private static async Task<T> WithinTimeLimit<T>(Task<T> task)
		{
			await WithinTimeLimit((Task)task);
			return await task;
		}

		private static async Task WithinTimeLimit(Task task)
		{
			var finished = await Task.WhenAny(task, Task.Delay(GiveUpAfterMilliseconds)) == task;
			Assert.IsTrue(finished, "Timed out waiting for the task");
			await task;
		}

		// Catches everything: an OperationCanceledException that escapes an async test is not reported as a failure.
		private static async Task<Exception> FailureWithinTimeLimit(Task task)
		{
			var finished = await Task.WhenAny(task, Task.Delay(GiveUpAfterMilliseconds)) == task;
			Assert.IsTrue(finished, "Timed out waiting for the task");

			try
			{
				await task;
				return null;
			}
			catch (Exception exception)
			{
				return exception;
			}
		}

		/// <summary>Sets ServiceKitSettings.DefaultTimeout for one test and puts it back afterwards.</summary>
		private sealed class DefaultTimeoutOverride : IDisposable
		{
			private const string DefaultTimeoutField = "_defaultTimeout";

			private readonly SerializedObject _settings;
			private readonly float _originalSeconds;

			public DefaultTimeoutOverride(float seconds)
			{
				_settings = new SerializedObject(ServiceKitSettings.Instance);
				var property = _settings.FindProperty(DefaultTimeoutField);
				_originalSeconds = property.floatValue;
				property.floatValue = seconds;
				_settings.ApplyModifiedPropertiesWithoutUndo();
			}

			public void Dispose()
			{
				_settings.Update();
				_settings.FindProperty(DefaultTimeoutField).floatValue = _originalSeconds;
				_settings.ApplyModifiedPropertiesWithoutUndo();
			}
		}
	}
}
