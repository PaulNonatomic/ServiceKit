using System;
using System.Collections;
using System.Linq;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nonatomic.ServiceKit.Tests.PlayMode
{
	/// <summary>
	/// Services across real additive scene loads and unloads: a persistent hub scene stays loaded while
	/// minigame scenes come and go.
	/// </summary>
	public class SceneLifetimeTests
	{
		public interface IPersistentService { }

		[Service(typeof(IPersistentService))]
		public class PersistentService : ServiceKitBehaviour, IPersistentService
		{
			protected override void InitializeService()
			{
				DontDestroyOnLoad(gameObject);
			}
		}

		public interface IMinigameService { }
		public interface ISessionService { }

		public class MinigameRoot : MonoBehaviour { }

		public class MinigameService : IMinigameService, IDisposable
		{
			public bool IsDisposed { get; private set; }

			public void Dispose()
			{
				IsDisposed = true;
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

		private const int MaxFramesToWait = 60;

		private ServiceKitLocator _locator;
		private GameObject _persistentObject;
		private Scene _minigameScene;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			if (_persistentObject != null) Object.Destroy(_persistentObject);
			if (_minigameScene.IsValid() && _minigameScene.isLoaded)
			{
				yield return SceneManager.UnloadSceneAsync(_minigameScene);
			}

			if (_locator == null) yield break;

			_locator.ClearServices();
			Object.Destroy(_locator);
			_locator = null;
		}

		[UnityTest]
		public IEnumerator ServiceMovedToDontDestroyOnLoadDuringInitialisation_SurvivesItsFirstSceneUnloading()
		{
			var service = CreatePersistentServiceInMinigameScene();
			yield return WaitUntilReady<IPersistentService>();
			Assert.AreEqual("DontDestroyOnLoad", _persistentObject.scene.name, "Test setup: the service should have moved itself");

			yield return SceneManager.UnloadSceneAsync(_minigameScene);

			Assert.IsTrue(_locator.IsServiceReady<IPersistentService>(),
				"A service that moved to DontDestroyOnLoad after registering must not be unregistered with its first scene");
			Assert.AreSame(service, _locator.GetService<IPersistentService>());
		}

		[UnityTest]
		public IEnumerator GetDontDestroyOnLoadServices_ListsAServiceThatMovedThereAfterRegistering()
		{
			var service = CreatePersistentServiceInMinigameScene();
			yield return WaitUntilReady<IPersistentService>();

			var persistent = _locator.GetDontDestroyOnLoadServices();

			Assert.IsTrue(persistent.Any(info => ReferenceEquals(info.Service, service)));
		}

		[UnityTest]
		public IEnumerator SceneOwnedPlainService_IsRemovedAndDisposed_WhenItsSceneUnloads()
		{
			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
			var minigameService = new MinigameService();
			var sessionService = new SessionService();
			_locator.Register(minigameService).As<IMinigameService>().OwnedBy(_minigameScene).Ready();
			_locator.Register(sessionService).As<ISessionService>().Ready();

			yield return SceneManager.UnloadSceneAsync(_minigameScene);

			Assert.IsFalse(_locator.IsServiceRegistered<IMinigameService>());
			Assert.IsTrue(minigameService.IsDisposed);
			Assert.AreSame(sessionService, _locator.GetService<ISessionService>());
			Assert.IsFalse(sessionService.IsDisposed);
		}

		[UnityTest]
		public IEnumerator NextMinigame_RegistersItsOwnService_AfterThePreviousMinigameUnloads()
		{
			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
			_locator.Register(new MinigameService()).As<IMinigameService>().OwnedBy(_minigameScene).Ready();
			yield return SceneManager.UnloadSceneAsync(_minigameScene);

			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
			var nextService = new MinigameService();
			_locator.Register(nextService).As<IMinigameService>().OwnedBy(_minigameScene).Ready();

			Assert.AreSame(nextService, _locator.GetService<IMinigameService>());
		}

		[UnityTest]
		public IEnumerator BehaviourOwnedPlainService_IsRemovedAndDisposed_AsSoonAsItsOwnerIsDestroyed()
		{
			_persistentObject = new GameObject("Minigame root");
			var owner = _persistentObject.AddComponent<MinigameRoot>();
			var minigameService = new MinigameService();
			_locator.Register(minigameService).As<IMinigameService>().OwnedBy(owner).Ready();

			Object.Destroy(_persistentObject);
			yield return null;

			Assert.IsFalse(_locator.IsServiceRegistered<IMinigameService>());
			Assert.IsTrue(minigameService.IsDisposed);
		}

		[UnityTest]
		public IEnumerator BehaviourOwnedPlainService_IsRemovedByCleanup_WhenAnOwnerThatNeverWokeIsDestroyed()
		{
			// Unity raises no destroy signal for a MonoBehaviour whose Awake never ran, so cleanup catches it.
			_persistentObject = new GameObject("Inactive minigame root");
			_persistentObject.SetActive(false);
			var owner = _persistentObject.AddComponent<MinigameRoot>();
			var minigameService = new MinigameService();
			_locator.Register(minigameService).As<IMinigameService>().OwnedBy(owner).Ready();

			Object.Destroy(_persistentObject);
			yield return null;
			_locator.CleanupDestroyedServices();

			Assert.IsFalse(_locator.IsServiceRegistered<IMinigameService>());
			Assert.IsTrue(minigameService.IsDisposed);
		}

		[UnityTest]
		public IEnumerator BehaviourOwnedPlainService_StaysWhileItsOwnerLives()
		{
			_persistentObject = new GameObject("Minigame root");
			var owner = _persistentObject.AddComponent<MinigameRoot>();
			var minigameService = new MinigameService();
			_locator.Register(minigameService).As<IMinigameService>().OwnedBy(owner).Ready();

			yield return null;

			Assert.AreSame(minigameService, _locator.GetService<IMinigameService>());
			Assert.IsFalse(minigameService.IsDisposed);
		}

		private PersistentService CreatePersistentServiceInMinigameScene()
		{
			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
			_persistentObject = new GameObject("Persistent service");
			_persistentObject.SetActive(false);
			SceneManager.MoveGameObjectToScene(_persistentObject, _minigameScene);

			var service = _persistentObject.AddComponent<PersistentService>();
			service.ServiceKitLocator = _locator;
			_persistentObject.SetActive(true);
			return service;
		}

		private IEnumerator WaitUntilReady<T>() where T : class
		{
			for (var frame = 0; frame < MaxFramesToWait && !_locator.IsServiceReady<T>(); frame++)
			{
				yield return null;
			}

			Assert.IsTrue(_locator.IsServiceReady<T>(), $"{typeof(T).Name} never became ready");
		}

		private static string UniqueSceneName()
		{
			return $"ServiceKitMinigame_{Guid.NewGuid():N}";
		}
	}
}
