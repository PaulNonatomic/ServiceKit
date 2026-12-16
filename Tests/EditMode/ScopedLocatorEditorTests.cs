using System.Linq;
using Nonatomic.ServiceKit;
using Nonatomic.ServiceKit.Editor;
using Nonatomic.ServiceKit.Editor.PropertyDrawer;
using Nonatomic.ServiceKit.Tests.PlayMode;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// Scoped locator assets in the editor: cleared on leaving play mode like any locator, listed with their
	/// parent, and never picked as the default that empty locator fields are filled with.
	/// </summary>
	[TestFixture]
	public class ScopedLocatorEditorTests
	{
		public interface IScopedThing { }
		public class ScopedThing : IScopedThing { }

		private const string FolderName = "ServiceKitScopedLocatorTemp";
		private const string FolderPath = "Assets/" + FolderName;

		private ServiceKitLocator _session;
		private ScopedServiceKitLocator _scope;
		private GameObject _sceneObject;

		[SetUp]
		public void Setup()
		{
			AssetDatabase.CreateFolder("Assets", FolderName);
			_session = CreateAsset(ScriptableObject.CreateInstance<ServiceKitLocator>(), "SessionLocator.asset");

			// Named so the default-locator heuristics would choose it, if scoped locators were candidates.
			_scope = CreateAsset(ScriptableObject.CreateInstance<ScopedServiceKitLocator>(), "ServiceKit.asset");
			_scope.Parent = _session;
		}

		[TearDown]
		public void TearDown()
		{
			if (_sceneObject != null) Object.DestroyImmediate(_sceneObject);
			_scope.ClearServices();
			_session.ClearServices();
			AssetDatabase.DeleteAsset(FolderPath);
		}

		[Test]
		public void LeavingPlayMode_ClearsScopedLocatorAssetsToo()
		{
			_scope.RegisterAndReadyService<IScopedThing>(new ScopedThing());

			ServiceKitPlayModeHandler.ClearAllServiceKitLocators();

			Assert.IsFalse(_scope.IsServiceRegistered<IScopedThing>());
		}

		[Test]
		public void LocatorList_ShowsAScopedLocatorWithItsParent()
		{
			var (locators, displayNames) = ServiceKitLocatorDrawer.GetAllServiceKitLocatorsWithDisplayNames();

			var scopeName = displayNames[locators.IndexOf(_scope)];

			StringAssert.Contains("scope of SessionLocator", scopeName);
		}

		[Test]
		public void AutoAssignment_NeverFillsAnEmptyFieldWithAScopedLocator()
		{
			_sceneObject = new GameObject("Scene holder");
			var holder = _sceneObject.AddComponent<LocatorFieldHolder>();

			ServiceKitAutoProcessor.ProcessSceneAutoAssignments();

			Assert.IsNotNull(holder.Locator, "Test setup: the session locator should have been assigned");
			Assert.IsNotInstanceOf<ScopedServiceKitLocator>(holder.Locator,
				"A scoped locator is opt-in: it must be assigned by hand, never as the project default");
		}

		private static T CreateAsset<T>(T asset, string fileName) where T : Object
		{
			AssetDatabase.CreateAsset(asset, $"{FolderPath}/{fileName}");
			return asset;
		}
	}
}
