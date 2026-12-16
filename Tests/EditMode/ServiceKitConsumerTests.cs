using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NUnit.Framework;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// A ServiceKitConsumer is injected and initialised like a ServiceKitBehaviour but never registers, so any
	/// number of instances (for example one per player) can run side by side.
	/// </summary>
	[TestFixture]
	public class ServiceKitConsumerTests
	{
		public interface IScoreService { }
		public class ScoreService : IScoreService { }

		public class PlayerAvatar : ServiceKitConsumer
		{
#pragma warning disable 0649 // written by injection
			[InjectService] private IScoreService _scoreService;
#pragma warning restore 0649

			public IScoreService ScoreService => _scoreService;
			public bool IsInitialised { get; private set; }

			public void RunAwake()
			{
				Awake();
			}

			protected override void InitializeService()
			{
				IsInitialised = true;
			}
		}

		private const int MaxPolls = 50;

		private ServiceKitLocator _locator;
		private GameObject _firstPlayer;
		private GameObject _secondPlayer;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
		}

		[TearDown]
		public void TearDown()
		{
			if (_firstPlayer != null) Object.DestroyImmediate(_firstPlayer);
			if (_secondPlayer != null) Object.DestroyImmediate(_secondPlayer);
			if (_locator == null) return;

			_locator.ClearServices();
			Object.DestroyImmediate(_locator);
			_locator = null;
		}

		[Test]
		public async Task EveryInstance_IsInjectedAndInitialised()
		{
			var score = new ScoreService();
			_locator.RegisterAndReadyService<IScoreService>(score);

			var first = CreatePlayer("Player 1", out _firstPlayer);
			var second = CreatePlayer("Player 2", out _secondPlayer);
			first.RunAwake();
			second.RunAwake();
			await WaitUntilInitialised(first, second);

			Assert.AreSame(score, first.ScoreService);
			Assert.AreSame(score, second.ScoreService);
			Assert.IsTrue(first.IsInitialised);
			Assert.IsTrue(second.IsInitialised);
		}

		[Test]
		public async Task Consumer_DoesNotRegisterItself()
		{
			_locator.RegisterAndReadyService<IScoreService>(new ScoreService());

			var player = CreatePlayer("Player 1", out _firstPlayer);
			player.RunAwake();
			await WaitUntilInitialised(player);

			Assert.IsFalse(_locator.IsServiceRegistered<PlayerAvatar>());
			Assert.AreEqual(1, _locator.GetAllServices().Count, "Only the score service should be registered");
		}

		[Test]
		public async Task Consumer_WaitsForAServiceThatBecomesReadyLater()
		{
			var player = CreatePlayer("Player 1", out _firstPlayer);
			player.RunAwake();
			Assert.IsFalse(player.IsInitialised, "Must not initialise before its dependency is ready");

			var score = new ScoreService();
			_locator.RegisterAndReadyService<IScoreService>(score);
			await WaitUntilInitialised(player);

			Assert.AreSame(score, player.ScoreService);
		}

		private PlayerAvatar CreatePlayer(string name, out GameObject gameObject)
		{
			gameObject = new GameObject(name);
			gameObject.SetActive(false);
			var player = gameObject.AddComponent<PlayerAvatar>();
			player.ServiceKitLocator = _locator;
			return player;
		}

		private static async Task WaitUntilInitialised(params PlayerAvatar[] players)
		{
			for (var poll = 0; poll < MaxPolls; poll++)
			{
				if (System.Array.TrueForAll(players, player => player.IsInitialised)) return;
				await Task.Delay(20);
			}
		}
	}
}
