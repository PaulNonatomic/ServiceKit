using System.IO;
using Nonatomic.ServiceKit;
using Nonatomic.ServiceKit.Editor;
using Nonatomic.ServiceKit.Tests.PlayMode;
using NUnit.Framework;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Tests.EditMode
{
	/// <summary>
	/// The editor fills empty ServiceKitLocator fields on scene objects and prefabs, and saves only the assets it
	/// changed: other unsaved work in the project stays unsaved. The passes are run directly, because in batch
	/// mode the editor neither pumps delayCall nor raises hierarchyChanged.
	/// </summary>
	[TestFixture]
	public class LocatorAutoAssignmentTests
	{
		private const string FolderName = "ServiceKitAutoAssignmentTemp";
		private const string FolderPath = "Assets/" + FolderName;
		private const string AssignedLocatorReference = "Locator: {fileID: 11400000";

		private GameObject _sceneObject;
		private GameObject _unrelatedPrefab;

		[SetUp]
		public void Setup()
		{
			AssetDatabase.CreateFolder("Assets", FolderName);
			var locator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			AssetDatabase.CreateAsset(locator, $"{FolderPath}/AutoAssignmentLocator.asset");

			// An asset with unsaved changes that ServiceKit has nothing to do with.
			_unrelatedPrefab = SavePrefab(new GameObject("Unrelated"), "Unrelated.prefab");
			_unrelatedPrefab.transform.localScale = Vector3.one * 2f;
			EditorUtility.SetDirty(_unrelatedPrefab);
		}

		[TearDown]
		public void TearDown()
		{
			if (_sceneObject != null) Object.DestroyImmediate(_sceneObject);
			AssetDatabase.DeleteAsset(FolderPath);
		}

		[Test]
		public void ImportedPrefabPass_SavesOnlyThePrefabItChanged()
		{
			var holderPath = SaveHolderPrefab();

			ServiceKitLocatorAutoAssigner.ProcessPendingPrefabs();

			StringAssert.Contains(AssignedLocatorReference, File.ReadAllText(holderPath), "The changed prefab must be saved");
			Assert.IsTrue(EditorUtility.IsDirty(_unrelatedPrefab), "Unsaved changes to an asset ServiceKit did not change must stay unsaved");
		}

		[Test]
		public void LoadedAssetPass_SavesOnlyThePrefabItChanged()
		{
			var holderPath = SaveHolderPrefab();

			ServiceKitAutoProcessor.ProcessPendingAutoAssignments();

			StringAssert.Contains(AssignedLocatorReference, File.ReadAllText(holderPath), "The changed prefab must be saved");
			Assert.IsTrue(EditorUtility.IsDirty(_unrelatedPrefab), "Unsaved changes to an asset ServiceKit did not change must stay unsaved");
		}

		[Test]
		public void ScenePass_GivesAnEmptyLocatorFieldALocator()
		{
			_sceneObject = new GameObject("Scene holder");
			var holder = _sceneObject.AddComponent<LocatorFieldHolder>();

			ServiceKitAutoProcessor.ProcessSceneAutoAssignments();

			Assert.IsNotNull(holder.Locator);
		}

		[Test]
		public void ScenePass_LeavesAnAssignedLocatorAlone()
		{
			var ownLocator = ScriptableObject.CreateInstance<ServiceKitLocator>();
			_sceneObject = new GameObject("Scene holder");
			var holder = _sceneObject.AddComponent<LocatorFieldHolder>();
			holder.Locator = ownLocator;

			ServiceKitAutoProcessor.ProcessSceneAutoAssignments();

			Assert.AreSame(ownLocator, holder.Locator);
			Object.DestroyImmediate(ownLocator);
		}

		private static string SaveHolderPrefab()
		{
			var source = new GameObject("Holder");
			source.AddComponent<LocatorFieldHolder>();
			SavePrefab(source, "Holder.prefab");
			return $"{FolderPath}/Holder.prefab";
		}

		private static GameObject SavePrefab(GameObject source, string fileName)
		{
			var prefab = PrefabUtility.SaveAsPrefabAsset(source, $"{FolderPath}/{fileName}");
			Object.DestroyImmediate(source);
			return prefab;
		}
	}
}
