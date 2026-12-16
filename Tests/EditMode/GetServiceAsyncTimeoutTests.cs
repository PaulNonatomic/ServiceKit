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
	/// GetServiceAsync without a cancellable token gives up after the default timeout from ServiceKitSettings;
	/// a caller that passes a token decides how long to wait. A wait that ends leaves nothing behind.
	/// </summary>
	[TestFixture]
	public class GetServiceAsyncTimeoutTests
	{
		public interface ILateService { }
		public class LateService : ILateService { }

		private const float ShortTimeoutSeconds = 0.2f;
		private const int GiveUpAfterMilliseconds = 3000;

		private ServiceKitLocator _locator;
		private DefaultTimeoutOverride _defaultTimeout;

		[SetUp]
		public void Setup()
		{
			_locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_defaultTimeout = new DefaultTimeoutOverride(ShortTimeoutSeconds);
		}

		[TearDown]
		public void TearDown()
		{
			_defaultTimeout.Dispose();
			if (_locator == null) return;

			_locator.ClearServices();
			Object.DestroyImmediate(_locator);
			_locator = null;
		}

		[Test]
		public async Task WithoutAToken_GivesUpAfterTheDefaultTimeout()
		{
			var wait = ToTask(_locator.GetServiceAsync<ILateService>());

			Assert.IsInstanceOf<TimeoutException>(await FailureOfFinishedWait(wait));
		}

		[Test]
		public async Task WithoutAToken_TheTimeoutNamesTheService()
		{
			var wait = ToTask(_locator.GetServiceAsync<ILateService>());

			var failure = await FailureOfFinishedWait(wait);

			StringAssert.Contains(nameof(ILateService), failure?.Message ?? string.Empty);
		}

		[Test]
		public async Task WithACancellableToken_TheDefaultTimeoutDoesNotApply()
		{
			using var waitForever = new CancellationTokenSource();
			var wait = ToTask(_locator.GetServiceAsync<ILateService>(waitForever.Token));

			await Task.Delay(TimeSpan.FromSeconds(ShortTimeoutSeconds * 3));
			Assert.IsFalse(wait.IsCompleted, "A caller with its own token decides how long to wait");

			var service = new LateService();
			_locator.RegisterAndReadyService<ILateService>(service);

			Assert.AreSame(service, await wait);
		}

		[Test]
		public async Task ServiceArrivingBeforeTheTimeout_IsReturned()
		{
			var wait = ToTask(_locator.GetServiceAsync<ILateService>());

			var service = new LateService();
			_locator.RegisterAndReadyService<ILateService>(service);

			Assert.AreSame(service, await wait);
		}

		[Test]
		public async Task CancelledWait_LeavesNoWaiterBehind()
		{
			using var cancellation = new CancellationTokenSource();
			var wait = ToTask(_locator.GetServiceAsync<ILateService>(cancellation.Token));

			cancellation.Cancel();
			await CaptureFailure(wait);

			Assert.AreEqual(0, _locator.CountWaiters(typeof(ILateService)));
		}

		[Test]
		public async Task TimedOutWait_LeavesNoWaiterBehind()
		{
			var wait = ToTask(_locator.GetServiceAsync<ILateService>());
			await FailureOfFinishedWait(wait);

			Assert.AreEqual(0, _locator.CountWaiters(typeof(ILateService)));
		}

		[Test]
		public async Task CancellingOneWait_LeavesTheOthersWaiting()
		{
			using var cancelled = new CancellationTokenSource();
			using var kept = new CancellationTokenSource();
			var cancelledWait = ToTask(_locator.GetServiceAsync<ILateService>(cancelled.Token));
			var keptWait = ToTask(_locator.GetServiceAsync<ILateService>(kept.Token));

			cancelled.Cancel();
			await CaptureFailure(cancelledWait);
			var service = new LateService();
			_locator.RegisterAndReadyService<ILateService>(service);

			Assert.AreSame(service, await keptWait);
			Assert.AreEqual(0, _locator.CountWaiters(typeof(ILateService)));
		}

#if SERVICEKIT_UNITASK
		private static Task<T> ToTask<T>(UniTask<T> wait) => wait.AsTask();
#else
		private static Task<T> ToTask<T>(Task<T> wait) => wait;
#endif

		// Fails the test if the wait is still pending, rather than awaiting it for ever.
		private static async Task<Exception> FailureOfFinishedWait(Task wait)
		{
			var finished = await Task.WhenAny(wait, Task.Delay(GiveUpAfterMilliseconds)) == wait;
			Assert.IsTrue(finished, "A wait without a token must end, not hang");
			return await CaptureFailure(wait);
		}

		// Catches everything: an OperationCanceledException that escapes an async test is not reported as a failure.
		private static async Task<Exception> CaptureFailure(Task wait)
		{
			try
			{
				await wait;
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
