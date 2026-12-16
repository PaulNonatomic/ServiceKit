using System;
using System.Collections;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Nonatomic.ServiceKit.Tests.PlayMode
{
	/// <summary>
	/// A minigame scene with its own ScopedServiceKitLocator, under a session locator that outlives it.
	/// </summary>
	public class ScopedServiceKitLocatorPlayModeTests
	{
		public interface ISessionThing { }
		public interface IMinigameThing { }
		public interface IMinigameTimer { }
		public class SessionThing : ISessionThing { }

		public class MinigameTimer : IMinigameTimer, IDisposable
		{
			public bool IsDisposed { get; private set; }

			public void Dispose()
			{
				IsDisposed = true;
			}
		}

		[Service(typeof(IMinigameThing))]
		public class MinigameBehaviour : ServiceKitBehaviour, IMinigameThing
		{
#pragma warning disable 0649 // written by injection
			[InjectService] private ISessionThing _session;
#pragma warning restore 0649

			public ISessionThing Session => _session;
		}

		private const float MaxSecondsToWait = 3f;

		private ServiceKitLocator _sessionLocator;
		private ScopedServiceKitLocator _minigameLocator;
		private SessionThing _session;
		private Scene _minigameScene;

		private IServiceLocator Scoped => _minigameLocator;

		[SetUp]
		public void SetUp()
		{
			_sessionLocator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_minigameLocator = ScriptableObject.CreateInstance<ScopedServiceKitLocator>();
			_minigameLocator.Parent = _sessionLocator;
			_session = new SessionThing();
			_sessionLocator.RegisterAndReadyService<ISessionThing>(_session);
			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
		}

		[UnityTearDown]
		public IEnumerator TearDown()
		{
			if (_minigameScene.IsValid() && _minigameScene.isLoaded)
			{
				yield return SceneManager.UnloadSceneAsync(_minigameScene);
			}

			_minigameLocator.ClearServices();
			_sessionLocator.ClearServices();
			Object.Destroy(_minigameLocator);
			Object.Destroy(_sessionLocator);
		}

		[UnityTest]
		public IEnumerator AMinigameBehaviourGetsSessionServicesThroughItsScope()
		{
			var minigame = SpawnInMinigameScene();

			yield return WaitUntilReady<IMinigameThing>(_minigameLocator);

			Assert.AreSame(_session, minigame.Session);
			Assert.AreSame(minigame, Scoped.GetService<IMinigameThing>());
		}

		[UnityTest]
		public IEnumerator TheSessionCannotSeeAMinigamesServices()
		{
			SpawnInMinigameScene();

			yield return WaitUntilReady<IMinigameThing>(_minigameLocator);

			Assert.IsFalse(_sessionLocator.TryGetService<IMinigameThing>(out _));
		}

		[UnityTest]
		public IEnumerator UnloadingTheMinigameEmptiesItsScopeAndLeavesTheSession()
		{
			SpawnInMinigameScene();

			yield return WaitUntilReady<IMinigameThing>(_minigameLocator);
			yield return SceneManager.UnloadSceneAsync(_minigameScene);
			yield return null;

			Assert.IsFalse(Scoped.IsServiceRegistered<IMinigameThing>());
			Assert.AreSame(_session, Scoped.GetService<ISessionThing>());
		}

		[UnityTest]
		public IEnumerator APlainServiceOwnedByTheMinigameSceneGoesWithIt()
		{
			var timer = new MinigameTimer();
			_minigameLocator.Register(timer).As<IMinigameTimer>().OwnedBy(_minigameScene).Ready();

			Assert.AreSame(timer, Scoped.GetService<IMinigameTimer>());

			yield return SceneManager.UnloadSceneAsync(_minigameScene);
			yield return null;

			Assert.IsFalse(Scoped.IsServiceRegistered<IMinigameTimer>());
			Assert.IsTrue(timer.IsDisposed);
		}

		[UnityTest]
		public IEnumerator AReloadedMinigameRegistersAgainInTheSameScope()
		{
			SpawnInMinigameScene();

			yield return WaitUntilReady<IMinigameThing>(_minigameLocator);
			yield return SceneManager.UnloadSceneAsync(_minigameScene);
			yield return null;

			_minigameScene = SceneManager.CreateScene(UniqueSceneName());
			var second = SpawnInMinigameScene();

			yield return WaitUntilReady<IMinigameThing>(_minigameLocator);

			Assert.AreSame(second, Scoped.GetService<IMinigameThing>());
			Assert.AreSame(_session, second.Session);
		}

		private MinigameBehaviour SpawnInMinigameScene()
		{
			var gameObject = new GameObject("Minigame");
			gameObject.SetActive(false);
			SceneManager.MoveGameObjectToScene(gameObject, _minigameScene);

			var minigame = gameObject.AddComponent<MinigameBehaviour>();
			minigame.ServiceKitLocator = _minigameLocator;
			gameObject.SetActive(true);

			return minigame;
		}

		private static IEnumerator WaitUntilReady<T>(IServiceLocator locator) where T : class
		{
			var deadline = Time.realtimeSinceStartup + MaxSecondsToWait;

			while (!locator.IsServiceReady<T>())
			{
				if (Time.realtimeSinceStartup > deadline)
				{
					Assert.Fail($"{typeof(T).Name} never became ready.");
				}

				yield return null;
			}
		}

		private static string UniqueSceneName()
		{
			return $"ServiceKitScopedMinigame_{Guid.NewGuid():N}";
		}
	}
}
