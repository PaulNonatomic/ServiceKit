using System.Collections;
using System.Text.RegularExpressions;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.TestTools;

namespace Nonatomic.ServiceKit.Tests.PlayMode
{
	/// <summary>
	/// A ServiceKitConsumer or ServiceKitBehaviour that wakes without a locator logs an error naming the object
	/// and skips injection and initialisation, instead of a warning followed by its dependents timing out.
	/// </summary>
	public class MissingLocatorTests
	{
		public interface IDependency { }
		public interface IProvided { }

		public class LocatorlessConsumer : ServiceKitConsumer
		{
#pragma warning disable 0649 // written by injection
			[InjectService] private IDependency _dependency;
#pragma warning restore 0649

			public IDependency Dependency => _dependency;
			public bool IsInitialised { get; private set; }

			protected override void InitializeService()
			{
				IsInitialised = true;
			}
		}

		[Service(typeof(IProvided))]
		public class LocatorlessProvider : ServiceKitBehaviour, IProvided
		{
			public bool IsInitialised { get; private set; }

			protected override void InitializeService()
			{
				IsInitialised = true;
			}
		}

		private GameObject _gameObject;

		[TearDown]
		public void TearDown()
		{
			if (_gameObject != null) Object.Destroy(_gameObject);
		}

		[UnityTest]
		public IEnumerator Consumer_WithoutALocator_LogsAnErrorAndIsNotInitialised()
		{
			LogAssert.Expect(LogType.Error, new Regex("LocatorlessConsumer on 'No locator' has no ServiceKitLocator"));

			_gameObject = new GameObject("No locator");
			var consumer = _gameObject.AddComponent<LocatorlessConsumer>();
			yield return WaitFrames(() => false);

			Assert.IsFalse(consumer.IsInitialised, "Initialising without its dependencies would only fail later");
		}

		[UnityTest]
		public IEnumerator Behaviour_WithoutALocator_LogsAnErrorAndIsNotInitialised()
		{
			LogAssert.Expect(LogType.Error, new Regex("LocatorlessProvider on 'No locator' has no ServiceKitLocator"));

			_gameObject = new GameObject("No locator");
			var provider = _gameObject.AddComponent<LocatorlessProvider>();
			yield return WaitFrames(() => false);

			Assert.IsFalse(provider.IsInitialised);
		}

		[UnityTest]
		public IEnumerator Behaviour_GivenALocatorStraightAfterAddComponent_IsRegisteredInitialisedAndReady()
		{
			// AddComponent runs Awake before the caller can assign a locator; UseLocator in the same frame is enough.
			var locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_gameObject = new GameObject("Late locator");
			var provider = _gameObject.AddComponent<LocatorlessProvider>();
			provider.UseLocator(locator);

			yield return WaitFrames(() => locator.IsServiceReady<IProvided>());

			Assert.IsTrue(provider.IsInitialised);
			Assert.IsTrue(locator.IsServiceReady<IProvided>());
			DestroyLocator(locator);
		}

		[UnityTest]
		public IEnumerator Consumer_GivenALocatorStraightAfterAddComponent_IsInjectedAndInitialised()
		{
			var locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			locator.RegisterAndReadyService<IDependency>(new Dependency());
			_gameObject = new GameObject("Late locator");
			var consumer = _gameObject.AddComponent<LocatorlessConsumer>();
			consumer.UseLocator(locator);

			yield return WaitFrames(() => consumer.IsInitialised);

			Assert.IsNotNull(consumer.Dependency, "The late locator must still be used for injection");
			Assert.IsTrue(consumer.IsInitialised);
			DestroyLocator(locator);
		}

		public class Dependency : IDependency { }

		private static IEnumerator WaitFrames(System.Func<bool> isDone)
		{
			for (var frame = 0; frame < 10 && !isDone(); frame++)
			{
				yield return null;
			}
		}

		private static void DestroyLocator(ServiceKitLocator locator)
		{
			locator.ClearServices();
			Object.Destroy(locator);
		}
	}
}
