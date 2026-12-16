using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Nonatomic.ServiceKit;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.TestTools;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// ServiceRegistered, ServiceReady and ServiceUnregistered let long-lived code (a hub) follow services that
	/// come and go with their scenes. Handlers run on the thread that made the change, with no lock held, so
	/// they may call back into the locator; a handler that throws is logged and the others still run.
	/// </summary>
	[TestFixture]
	public class ServiceLifecycleEventTests
	{
		public interface IAlpha { }
		public interface IBeta { }
		public class Alpha : IAlpha { }
		public class Beta : IBeta { }

		public class DisposableAlpha : IAlpha, IDisposable
		{
			public bool IsDisposed { get; private set; }

			public void Dispose()
			{
				IsDisposed = true;
			}
		}

		private ServiceKitLocator _locator;
		private List<string> _events;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_events = new List<string>();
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
		public void RegisterAndReady_RaisesRegisteredThenReady()
		{
			RecordAllEvents();
			var alpha = new Alpha();
			ServiceInfo readyInfo = null;
			_locator.ServiceReady += info => readyInfo = info;

			_locator.RegisterAndReadyService<IAlpha>(alpha);

			CollectionAssert.AreEqual(new[] { "Registered IAlpha", "Ready IAlpha" }, _events);
			Assert.AreSame(alpha, readyInfo.Service);
		}

		[Test]
		public void UnregisterService_RaisesUnregistered()
		{
			_locator.RegisterAndReadyService<IAlpha>(new Alpha());
			RecordAllEvents();

			_locator.UnregisterService<IAlpha>();

			CollectionAssert.AreEqual(new[] { "Unregistered IAlpha" }, _events);
		}

		[Test]
		public void UnregisteringAServiceThatWasNeverRegistered_RaisesNothing()
		{
			RecordAllEvents();

			_locator.UnregisterService<IAlpha>();

			CollectionAssert.IsEmpty(_events);
		}

		[Test]
		public void SceneUnload_RaisesUnregistered_BeforeTheOwnedServiceIsDisposed()
		{
			var scene = SceneManager.GetActiveScene();
			var alpha = new DisposableAlpha();
			_locator.Register(alpha).As<IAlpha>().OwnedBy(scene).Ready();
			bool? disposedWhenNotified = null;
			_locator.ServiceUnregistered += info => disposedWhenNotified = alpha.IsDisposed;

			_locator.UnregisterServicesFromScene(scene);

			Assert.AreEqual(false, disposedWhenNotified, "Handlers run before the owned service is disposed");
			Assert.IsTrue(alpha.IsDisposed);
		}

		[Test]
		public void ClearServices_RaisesUnregisteredForEveryService()
		{
			_locator.RegisterAndReadyService<IAlpha>(new Alpha());
			_locator.RegisterService<IBeta>(new Beta());
			RecordAllEvents();

			_locator.ClearServices();

			CollectionAssert.AreEquivalent(new[] { "Unregistered IAlpha", "Unregistered IBeta" }, _events);
		}

		[Test]
		public void Handler_CanChangeTheLocator_AndItsEventsArriveBeforeItReturns()
		{
			_locator.RegisterAndReadyService<IAlpha>(new Alpha());
			RecordAllEvents();
			_locator.ServiceUnregistered += info =>
			{
				if (info.ServiceType != typeof(IAlpha)) return;

				_locator.RegisterAndReadyService<IBeta>(new Beta());
				_events.Add("Handler returning");
			};

			_locator.UnregisterService<IAlpha>();

			CollectionAssert.AreEqual(
				new[] { "Unregistered IAlpha", "Registered IBeta", "Ready IBeta", "Handler returning" },
				_events);
			Assert.IsTrue(_locator.IsServiceReady<IBeta>());
		}

		[Test]
		public void HandlerThatThrows_IsLogged_AndTheOtherHandlersStillRun()
		{
			var laterHandlerRan = false;
			_locator.ServiceRegistered += _ => throw new InvalidOperationException("handler failed on purpose");
			_locator.ServiceRegistered += _ => laterHandlerRan = true;
			LogAssert.Expect(LogType.Exception, new Regex("handler failed on purpose"));

			_locator.RegisterService<IAlpha>(new Alpha());

			Assert.IsTrue(laterHandlerRan);
			Assert.IsTrue(_locator.IsServiceRegistered<IAlpha>(), "A failing handler must not undo the change");
		}

		[Test]
		public void Handlers_RunWithoutTheLocatorLocked()
		{
			var otherThreadGotIn = false;
			_locator.ServiceRegistered += _ =>
			{
				// If the locator were still locked, this call from another thread would block.
				var otherThread = Task.Run(() => _locator.IsServiceRegistered<IBeta>());
				otherThreadGotIn = otherThread.Wait(TimeSpan.FromSeconds(2));
			};

			_locator.RegisterService<IAlpha>(new Alpha());

			Assert.IsTrue(otherThreadGotIn, "Handlers must run after the locator releases its lock");
		}

		[Test]
		public async Task Handlers_RunOnTheThreadThatMadeTheChange()
		{
			var handlerThreadId = -1;
			_locator.ServiceRegistered += _ => handlerThreadId = Thread.CurrentThread.ManagedThreadId;

			var changeThreadId = await Task.Run(() =>
			{
				_locator.RegisterService<IAlpha>(new Alpha());
				return Thread.CurrentThread.ManagedThreadId;
			});

			Assert.AreEqual(changeThreadId, handlerThreadId);
		}

		[Test]
		public void MultiTypeRegistration_RaisesOneEventPerType()
		{
			RecordAllEvents();

			_locator.Register(new MultiService()).As<IAlpha>().As<IBeta>().Ready();

			CollectionAssert.AreEqual(
				new[] { "Registered IAlpha", "Registered IBeta", "Ready IAlpha", "Ready IBeta" },
				_events);
		}

		public class MultiService : IAlpha, IBeta { }

		private void RecordAllEvents()
		{
			_locator.ServiceRegistered += info => _events.Add($"Registered {info.ServiceType.Name}");
			_locator.ServiceReady += info => _events.Add($"Ready {info.ServiceType.Name}");
			_locator.ServiceUnregistered += info => _events.Add($"Unregistered {info.ServiceType.Name}");
		}
	}
}
