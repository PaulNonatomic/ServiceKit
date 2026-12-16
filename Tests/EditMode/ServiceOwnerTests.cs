using System;
using System.Linq;
using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NSubstitute;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// A service registered with an owner (a scene or a MonoBehaviour) is removed when its owner goes, and
	/// disposed if it is IDisposable. A plain C# service registered without an owner stays for the session.
	/// </summary>
	[TestFixture]
	public class ServiceOwnerTests
	{
		public interface IScopedService { }
		public interface IOtherScopedService { }
		public interface ISessionService { }

		public class ScopedService : IScopedService, IOtherScopedService, IDisposable
		{
			public int DisposeCount { get; private set; }

			public void Dispose()
			{
				DisposeCount++;
			}
		}

		public class SessionService : ISessionService, IDisposable
		{
			public bool IsDisposed { get; private set; }

			public void Dispose()
			{
				IsDisposed = true;
			}
		}

		public class OwnerBehaviour : MonoBehaviour { }

		private ServiceKitLocator _locator;
		private GameObject _ownerObject;

		private static Scene ActiveScene => SceneManager.GetActiveScene();

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
		}

		[TearDown]
		public void TearDown()
		{
			if (_ownerObject != null) Object.DestroyImmediate(_ownerObject);
			if (_locator == null) return;

			_locator.ClearServices();
			Object.DestroyImmediate(_locator);
			_locator = null;
		}

		[Test]
		public void SceneOwnedService_IsRemovedAndDisposed_WhenItsSceneUnloads()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(ActiveScene).Ready();

			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.IsFalse(_locator.IsServiceRegistered<IScopedService>());
			Assert.AreEqual(1, scoped.DisposeCount);
		}

		[Test]
		public void PlainServiceWithoutOwner_StaysForTheSession()
		{
			var session = new SessionService();
			_locator.Register(session).As<ISessionService>().Ready();

			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.AreSame(session, _locator.GetService<ISessionService>());
			Assert.IsFalse(session.IsDisposed);
		}

		[Test]
		public void MultiTypeOwnedService_IsDisposedOnce()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().As<IOtherScopedService>().OwnedBy(ActiveScene).Ready();

			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.IsFalse(_locator.IsServiceRegistered<IScopedService>());
			Assert.IsFalse(_locator.IsServiceRegistered<IOtherScopedService>());
			Assert.AreEqual(1, scoped.DisposeCount);
		}

		[Test]
		public void OwnedService_IsNotDisposed_WhileItStillProvidesAnotherType()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(ActiveScene).Ready();
			_locator.Register(scoped).As<IOtherScopedService>().Ready();

			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.IsFalse(_locator.IsServiceRegistered<IScopedService>());
			Assert.AreSame(scoped, _locator.GetService<IOtherScopedService>());
			Assert.AreEqual(0, scoped.DisposeCount);
		}

		[Test]
		public void BehaviourOwnedService_IsRemovedAndDisposedByCleanup_OnceItsOwnerIsDestroyed()
		{
			// In play mode an owner that has run Awake removes the service as it is destroyed (see the PlayMode
			// SceneLifetimeTests). In edit mode its Awake never runs and Unity raises no destroy signal, so
			// cleanup catches it.
			_ownerObject = new GameObject("Owner");
			var owner = _ownerObject.AddComponent<OwnerBehaviour>();
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(owner).Ready();

			Object.DestroyImmediate(_ownerObject);
			_locator.CleanupDestroyedServices();

			Assert.IsFalse(_locator.IsServiceRegistered<IScopedService>());
			Assert.AreEqual(1, scoped.DisposeCount);
		}

		[Test]
		public void BehaviourOwnedService_IsRemovedWithAnySceneUnload_OnceItsOwnerIsDestroyed()
		{
			_ownerObject = new GameObject("Owner");
			var owner = _ownerObject.AddComponent<OwnerBehaviour>();
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(owner).Ready();

			Object.DestroyImmediate(_ownerObject);
			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.IsFalse(_locator.IsServiceRegistered<IScopedService>());
			Assert.AreEqual(1, scoped.DisposeCount);
		}

		[Test]
		public void BehaviourOwnedService_StaysWhileItsOwnerLives()
		{
			_ownerObject = new GameObject("Owner");
			var owner = _ownerObject.AddComponent<OwnerBehaviour>();
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(owner).Ready();

			_locator.CleanupDestroyedServices();

			Assert.AreSame(scoped, _locator.GetService<IScopedService>());
			Assert.AreEqual(0, scoped.DisposeCount);
		}

		[Test]
		public void OwnedService_UnregisteredByHand_IsNotDisposed()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(ActiveScene).Ready();

			_locator.UnregisterService<IScopedService>();
			_locator.UnregisterServicesFromScene(ActiveScene);

			Assert.AreEqual(0, scoped.DisposeCount, "Whoever unregisters a service by hand owns its disposal");
		}

		[Test]
		public async Task WaitersForASceneOwnedService_FailWhenTheSceneUnloads()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(ActiveScene).Register();
			var wait = _locator.GetServiceAsync<IScopedService>();

			_locator.UnregisterServicesFromScene(ActiveScene);

			// Catch everything: ServiceUnregisteredException is an OperationCanceledException, and an async test
			// that ends cancelled is not reported as a failure.
			Exception failure = null;
			try
			{
				await wait;
			}
			catch (Exception exception)
			{
				failure = exception;
			}

			Assert.IsInstanceOf<ServiceUnregisteredException>(failure, "A wait for a service whose scene unloaded must fail at once");
		}

		[Test]
		public void GetServicesInScene_IncludesServicesOwnedByThatScene()
		{
			var scoped = new ScopedService();
			_locator.Register(scoped).As<IScopedService>().OwnedBy(ActiveScene).Ready();
			_locator.Register(new SessionService()).As<ISessionService>().Ready();

			var inScene = _locator.GetServicesInScene(ActiveScene.name);

			Assert.IsTrue(inScene.Any(info => ReferenceEquals(info.Service, scoped)));
			Assert.IsFalse(inScene.Any(info => info.Service is SessionService));
		}

		[Test]
		public void OwnedBy_InvalidScene_Throws()
		{
			Assert.Throws<ArgumentException>(() => _locator.Register(new ScopedService()).OwnedBy(default(Scene)));
		}

		[Test]
		public void OwnedBy_DestroyedOwner_Throws()
		{
			_ownerObject = new GameObject("Owner");
			var owner = _ownerObject.AddComponent<OwnerBehaviour>();
			Object.DestroyImmediate(_ownerObject);

			Assert.Throws<ArgumentNullException>(() => _locator.Register(new ScopedService()).OwnedBy(owner));
		}

		[Test]
		public void OwnedBy_OnALocatorWithoutOwnerSupport_ThrowsBeforeRegistering()
		{
			var locator = Substitute.For<IServiceLocator>();
			var builder = new ServiceRegistrationBuilder(locator, new ScopedService());

			Assert.Throws<NotSupportedException>(() => builder.As<IScopedService>().OwnedBy(ActiveScene).Ready());
			locator.DidNotReceiveWithAnyArgs().RegisterService(default(Type), default(object), default(string));
		}
	}
}
