using System;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// A service type has one provider at a time. These tests cover duplicate registration, instance-checked
	/// ready/unregister, and a ServiceKitBehaviour withdrawing its registration when it can never become ready.
	/// </summary>
	[TestFixture]
	public class ServiceOwnershipTests
	{
		public interface IOwnedService { }
		public class OwnedService : IOwnedService { }
		public class OwnedMonoService : MonoBehaviour, IOwnedService { }

		[Service(typeof(IOwnedService))]
		public class OwnedBehaviour : ServiceKitBehaviour, IOwnedService
		{
			public void RegisterForTest() => RegisterServiceWithLocator();
			public void ReadyForTest() => MarkServiceAsReady();
			public void UnregisterForTest() => UnregisterServiceFromLocator();
			public bool RegisteredForTest => IsServiceRegistered;
		}

		[Service(typeof(IOwnedService))]
		public class ThrowingInitBehaviour : ServiceKitBehaviour, IOwnedService
		{
			public void RunAwake() => Awake();
			protected override void InitializeService() => throw new InvalidOperationException("init failed on purpose");
		}

		private ServiceKitLocator _locator;
		private GameObject _goA;
		private GameObject _goB;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
		}

		[TearDown]
		public void TearDown()
		{
			if (_goA != null) Object.DestroyImmediate(_goA);
			if (_goB != null) Object.DestroyImmediate(_goB);
			if (_locator == null) return;
			_locator.ClearServices();
			Object.DestroyImmediate(_locator);
			_locator = null;
		}

		[Test]
		public void Register_DifferentInstanceWhileReady_ThrowsAndKeepsOriginal()
		{
			var original = new OwnedService();
			_locator.RegisterAndReadyService<IOwnedService>(original);

			var exception = Assert.Throws<ServiceAlreadyRegisteredException>(
				() => _locator.RegisterService<IOwnedService>(new OwnedService()));

			Assert.AreEqual(typeof(IOwnedService), exception.ServiceType);
			Assert.AreSame(original, exception.ExistingService);
			Assert.AreSame(original, _locator.GetService<IOwnedService>());
		}

		[Test]
		public void Register_DifferentInstanceWhileNotReady_ThrowsAndKeepsOriginal()
		{
			var original = new OwnedService();
			_locator.RegisterService<IOwnedService>(original);

			Assert.Throws<ServiceAlreadyRegisteredException>(
				() => _locator.RegisterService<IOwnedService>(new OwnedService()));

			Assert.IsTrue(_locator.IsRegisteredInstance(typeof(IOwnedService), original));
			_locator.ReadyService<IOwnedService>();
			Assert.AreSame(original, _locator.GetService<IOwnedService>());
		}

		[Test]
		public void RegisterAndReady_DifferentInstance_ThrowsAlreadyRegistered()
		{
			_locator.RegisterAndReadyService<IOwnedService>(new OwnedService());

			// Previously the duplicate was silently ignored and ReadyService then threw a misleading
			// "must be registered first".
			Assert.Throws<ServiceAlreadyRegisteredException>(
				() => _locator.RegisterAndReadyService<IOwnedService>(new OwnedService()));
		}

		[Test]
		public void Register_SameInstanceAgain_IsNoOp()
		{
			var service = new OwnedService();
			_locator.RegisterAndReadyService<IOwnedService>(service);

			Assert.DoesNotThrow(() => _locator.RegisterAndReadyService<IOwnedService>(service));
			Assert.AreSame(service, _locator.GetService<IOwnedService>());
		}

		[Test]
		public void Register_ReplacesDestroyedHolder()
		{
			_goA = new GameObject("Destroyed holder");
			var destroyed = _goA.AddComponent<OwnedMonoService>();
			_locator.RegisterAndReadyService<IOwnedService>(destroyed);
			Object.DestroyImmediate(_goA);

			var replacement = new OwnedService();
			Assert.DoesNotThrow(() => _locator.RegisterAndReadyService<IOwnedService>(replacement));
			Assert.AreSame(replacement, _locator.GetService<IOwnedService>());
		}

		[Test]
		public void UnregisterServiceInstance_OnlyRemovesItsOwnRegistration()
		{
			var current = new OwnedService();
			_locator.RegisterAndReadyService<IOwnedService>(current);

			Assert.IsFalse(_locator.UnregisterServiceInstance(typeof(IOwnedService), new OwnedService()));
			Assert.AreSame(current, _locator.GetService<IOwnedService>());

			Assert.IsTrue(_locator.UnregisterServiceInstance(typeof(IOwnedService), current));
			Assert.IsFalse(_locator.IsServiceRegistered<IOwnedService>());
		}

		[Test]
		public void ReadyServiceInstance_OnlyReadiesItsOwnRegistration()
		{
			var current = new OwnedService();
			_locator.RegisterService<IOwnedService>(current);

			Assert.IsFalse(_locator.ReadyServiceInstance(typeof(IOwnedService), new OwnedService()));
			Assert.IsFalse(_locator.IsServiceReady<IOwnedService>());

			Assert.IsTrue(_locator.ReadyServiceInstance(typeof(IOwnedService), current));
			Assert.IsTrue(_locator.IsServiceReady<IOwnedService>());
		}

		[Test]
		public void ReadyService_WhenAlreadyReady_DoesNotThrow()
		{
			_locator.RegisterAndReadyService<IOwnedService>(new OwnedService());
			Assert.DoesNotThrow(() => _locator.ReadyService<IOwnedService>());
		}

		[Test]
		public void DuplicateBehaviour_IsRejected_AndCannotRemoveTheLiveProvider()
		{
			_goA = new GameObject("Provider A");
			var first = _goA.AddComponent<OwnedBehaviour>();
			first.ServiceKitLocator = _locator;
			first.RegisterForTest();
			first.ReadyForTest();

			_goB = new GameObject("Provider B");
			var duplicate = _goB.AddComponent<OwnedBehaviour>();
			duplicate.ServiceKitLocator = _locator;

			LogAssert.Expect(LogType.Error, new Regex("was not registered"));
			duplicate.RegisterForTest();

			Assert.IsFalse(duplicate.RegisteredForTest, "The duplicate must not consider itself registered");

			// Tearing the duplicate down must leave the live provider in place.
			duplicate.UnregisterForTest();
			Assert.AreSame(first, _locator.GetService<IOwnedService>());

			// Tearing down the real provider removes it.
			first.UnregisterForTest();
			Assert.IsFalse(_locator.IsServiceRegistered<IOwnedService>());
		}

		[Test]
		public void OldProviderTeardown_DoesNotRemoveItsReplacement()
		{
			_goA = new GameObject("Old provider");
			var oldProvider = _goA.AddComponent<OwnedBehaviour>();
			oldProvider.ServiceKitLocator = _locator;
			oldProvider.RegisterForTest();
			oldProvider.ReadyForTest();

			// The registration is replaced (e.g. the old scene's cleanup ran first, then the new copy loaded).
			_locator.UnregisterService<IOwnedService>();
			var replacement = new OwnedService();
			_locator.RegisterAndReadyService<IOwnedService>(replacement);

			// The old provider's own teardown arrives late.
			oldProvider.UnregisterForTest();

			Assert.AreSame(replacement, _locator.GetService<IOwnedService>());
		}

		[Test]
		public async Task FailedInitialization_WithdrawsRegistration()
		{
			_goA = new GameObject("Throwing init");
			_goA.SetActive(false);
			var behaviour = _goA.AddComponent<ThrowingInitBehaviour>();
			behaviour.ServiceKitLocator = _locator;

			LogAssert.Expect(LogType.Exception, new Regex("init failed on purpose"));
			behaviour.RunAwake();

			// Awake is async void; give the initialisation sequence a moment to complete.
			for (var i = 0; i < 50 && _locator.IsServiceRegistered<IOwnedService>(); i++)
			{
				await Task.Delay(20);
			}

			Assert.IsFalse(_locator.IsServiceRegistered<IOwnedService>(),
				"A service whose initialisation failed must not stay registered, or its dependents wait out their timeout");
		}

		[Test]
		public void RegisterServiceFactory_ReadiesTheService()
		{
			_locator.RegisterServiceFactory<IOwnedService>(() => new OwnedService());

			Assert.IsTrue(_locator.IsServiceReady<IOwnedService>());
			Assert.IsTrue(_locator.HasService<IOwnedService>());
		}

		[Test]
		public void GetServicesInScene_UsesRuntimeSceneData()
		{
			_goA = new GameObject("Scene service");
			var mb = _goA.AddComponent<OwnedMonoService>();
			_locator.RegisterAndReadyService<IOwnedService>(mb);
			_locator.RegisterAndReadyService(new PlainForSceneTest());

			var inScene = _locator.GetServicesInScene(_goA.scene.name);

			Assert.AreEqual(1, inScene.Count(s => ReferenceEquals(s.Service, mb)));
			Assert.IsFalse(inScene.Any(s => s.Service is PlainForSceneTest), "Plain C# services belong to no scene");
		}

		public class PlainForSceneTest { }
	}
}
