using System;
using System.Collections.Generic;
using System.Linq;
using Nonatomic.ServiceKit.Editor.Utils;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nonatomic.ServiceKit.Editor
{
	/// <summary>
	/// Automatically assigns default ServiceKitLocator references without requiring inspector viewing
	/// </summary>
	public class ServiceKitLocatorAutoAssigner : AssetPostprocessor
	{
		/// <summary>
		/// Process all assets in the project to auto-assign ServiceKitLocator references
		/// </summary>
		[MenuItem("Tools/ServiceKit/Auto-Assign ServiceKit Locators")]
		public static void AutoAssignAllServiceKitLocators()
		{
			var defaultLocator = GetDefaultServiceKitLocator();

			if (defaultLocator == null)
			{
				EditorUtility.DisplayDialog(
					"No ServiceKitLocator Found",
					"No ServiceKitLocator asset was found in your project.\n\n" +
					"Please create one first using:\n" +
					"Tools > ServiceKit > Create Default ServiceKit Locator",
					"OK"
				);
				return;
			}

			if (EditorApplication.isPlayingOrWillChangePlaymode)
			{
				EditorUtility.DisplayDialog("Auto-Assign ServiceKit Locators", "Exit Play Mode before auto-assigning locators.", "OK");
				return;
			}

			// Only the project's own assets: package prefabs and scenes are never modified.
			var prefabGuids = AssetDatabase.FindAssets("t:Prefab", new[] { "Assets" });
			var sceneGuids = AssetDatabase.FindAssets("t:Scene", new[] { "Assets" });
			var prefabCount = prefabGuids.Length;
			var sceneCount = sceneGuids.Length;
			var totalAssets = prefabCount + sceneCount;

			var proceed = EditorUtility.DisplayDialog(
				"Auto-Assign ServiceKit Locators",
				$"This will scan all prefabs and scenes in your project and automatically assign the default ServiceKitLocator to any ServiceKitBehaviour components that don't have one set.\n\n" +
				$"Default Locator: {defaultLocator.name}\n" +
				$"Assets to scan: {totalAssets} ({prefabCount} prefabs, {sceneCount} scenes)\n\n" +
				"This operation may take a few moments.\n\n" +
				"Continue?",
				"Continue",
				"Cancel"
			);

			if (!proceed)
			{
				return;
			}

			var processedCount = 0;

			var allGuids = prefabGuids.Concat(sceneGuids).ToArray();

			EditorUtility.DisplayProgressBar("ServiceKit Auto-Assignment", "Processing assets...", 0f);

			try
			{
				for (int i = 0; i < allGuids.Length; i++)
				{
					var guid = allGuids[i];
					var assetPath = AssetDatabase.GUIDToAssetPath(guid);
					
					EditorUtility.DisplayProgressBar("ServiceKit Auto-Assignment", 
						$"Processing {System.IO.Path.GetFileName(assetPath)}...", 
						(float)i / allGuids.Length);

					if (ProcessAsset(assetPath, defaultLocator))
					{
						processedCount++;
					}
				}
			}
			finally
			{
				EditorUtility.ClearProgressBar();
			}

			AssetDatabase.SaveAssets();
			Debug.Log($"[ServiceKit] Auto-assigned ServiceKitLocator to {processedCount} assets.");
		}

		/// <summary>
		/// Called after assets are imported. Queues the project's own imported or moved prefabs for
		/// auto-assignment once the import has finished.
		///
		/// Scenes are deliberately never processed here. Opening scenes from inside an import callback is
		/// unsafe: on a fresh Library every scene in the project and in every package is imported, and
		/// opening each of them mid-import crashed the editor. Scenes that are open are already handled by
		/// <see cref="ServiceKitAutoProcessor"/>; closed scenes can be processed from the
		/// Tools/ServiceKit/Auto-Assign ServiceKit Locators menu item.
		/// </summary>
		static void OnPostprocessAllAssets(string[] importedAssets, string[] deletedAssets, string[] movedAssets, string[] movedFromAssetPaths)
		{
			foreach (var assetPath in importedAssets.Concat(movedAssets))
			{
				if (IsProjectAsset(assetPath) && assetPath.EndsWith(".prefab", StringComparison.OrdinalIgnoreCase))
				{
					_pendingPrefabPaths.Add(assetPath);
				}
			}

			SchedulePendingPrefabPass();
		}

		private static readonly HashSet<string> _pendingPrefabPaths = new HashSet<string>();
		private static bool _prefabPassScheduled;

		private static void SchedulePendingPrefabPass()
		{
			if (_pendingPrefabPaths.Count == 0 || _prefabPassScheduled) return;

			_prefabPassScheduled = true;
			EditorApplication.delayCall += ProcessPendingPrefabs;
		}

		/// <summary>
		/// Runs outside the import callback, so editing and saving prefab assets cannot re-enter the import.
		/// </summary>
		private static void ProcessPendingPrefabs()
		{
			_prefabPassScheduled = false;

			// Still importing or compiling: try again on a later editor tick.
			if (EditorApplication.isUpdating || EditorApplication.isCompiling)
			{
				SchedulePendingPrefabPass();
				return;
			}

			var paths = _pendingPrefabPaths.ToArray();
			_pendingPrefabPaths.Clear();

			if (EditorApplication.isPlayingOrWillChangePlaymode) return;

			var defaultLocator = GetDefaultServiceKitLocator();
			if (defaultLocator == null) return;

			var processedAny = false;
			foreach (var assetPath in paths)
			{
				if (ProcessPrefab(assetPath, defaultLocator))
				{
					processedAny = true;
				}
			}

			if (processedAny)
			{
				AssetDatabase.SaveAssets();
			}
		}

		/// <summary>
		/// True for assets under the project's Assets folder. Package contents (Packages/...) are never
		/// modified: they are read-only when installed from a registry or git, and belong to someone else
		/// when embedded.
		/// </summary>
		private static bool IsProjectAsset(string assetPath)
		{
			return !string.IsNullOrEmpty(assetPath) && assetPath.StartsWith("Assets/", StringComparison.Ordinal);
		}

		/// <summary>
		/// Process a single asset (prefab or scene) for ServiceKitLocator auto-assignment
		/// </summary>
		private static bool ProcessAsset(string assetPath, ServiceKitLocator defaultLocator)
		{
			var modified = false;

			if (assetPath.EndsWith(".prefab"))
			{
				modified = ProcessPrefab(assetPath, defaultLocator);
			}
			else if (assetPath.EndsWith(".unity"))
			{
				modified = ProcessScene(assetPath, defaultLocator);
			}

			return modified;
		}

		/// <summary>
		/// Process a prefab for ServiceKitLocator references
		/// </summary>
		private static bool ProcessPrefab(string prefabPath, ServiceKitLocator defaultLocator)
		{
			var prefab = AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
			if (prefab == null) return false;

			var modified = false;
			var components = prefab.GetComponentsInChildren<MonoBehaviour>(true);

			foreach (var component in components)
			{
				if (component == null) continue;

				var serializedObject = new SerializedObject(component);
				if (ProcessSerializedObject(serializedObject, defaultLocator))
				{
					serializedObject.ApplyModifiedProperties();
					modified = true;
				}
			}

			if (modified)
			{
				EditorUtility.SetDirty(prefab);
			}

			return modified;
		}

		/// <summary>
		/// Process a scene for ServiceKitLocator references. Only called from the manual menu item,
		/// never during an import.
		/// </summary>
		private static bool ProcessScene(string scenePath, ServiceKitLocator defaultLocator)
		{
			var existing = SceneManager.GetSceneByPath(scenePath);

			// Already open: edit in place and leave saving to the user, so their unrelated unsaved changes
			// in that scene are neither written nor discarded.
			if (existing.IsValid() && existing.isLoaded)
			{
				var changedOpenScene = ProcessSceneObjects(existing, defaultLocator);
				if (changedOpenScene)
				{
					EditorSceneManager.MarkSceneDirty(existing);
				}

				return changedOpenScene;
			}

			// In the hierarchy but unloaded: put it back that way afterwards rather than removing it.
			var wasInHierarchy = existing.IsValid();
			var sceneToProcess = EditorSceneManager.OpenScene(scenePath, OpenSceneMode.Additive);
			if (!sceneToProcess.IsValid()) return false;

			try
			{
				var modified = ProcessSceneObjects(sceneToProcess, defaultLocator);
				if (modified)
				{
					EditorSceneManager.MarkSceneDirty(sceneToProcess);
					EditorSceneManager.SaveScene(sceneToProcess);
				}

				return modified;
			}
			finally
			{
				// This code opened the scene, so it is the one to close it.
				EditorSceneManager.CloseScene(sceneToProcess, !wasInHierarchy);
			}
		}

		private static bool ProcessSceneObjects(Scene scene, ServiceKitLocator defaultLocator)
		{
			var modified = false;

			foreach (var rootObject in scene.GetRootGameObjects())
			{
				var components = rootObject.GetComponentsInChildren<MonoBehaviour>(true);

				foreach (var component in components)
				{
					if (component == null) continue;

					var serializedObject = new SerializedObject(component);
					if (ProcessSerializedObject(serializedObject, defaultLocator))
					{
						serializedObject.ApplyModifiedProperties();
						modified = true;
					}
				}
			}

			return modified;
		}

		/// <summary>
		/// Process a SerializedObject for ServiceKitLocator field assignment
		/// </summary>
		private static bool ProcessSerializedObject(SerializedObject serializedObject, ServiceKitLocator defaultLocator)
		{
			var modified = false;
			var property = serializedObject.GetIterator();
			
			// Iterate through all properties
			if (property.NextVisible(true))
			{
				do
				{
					if (property.propertyType == SerializedPropertyType.ObjectReference &&
						property.objectReferenceValue == null)
					{
						// Check if this field expects a ServiceKitLocator
						var fieldType = GetPropertyFieldType(property);
						if (fieldType == typeof(ServiceKitLocator))
						{
							property.objectReferenceValue = defaultLocator;
							modified = true;
						}
					}
				}
				while (property.NextVisible(false));
			}

			return modified;
		}

		/// <summary>
		/// Get the field type of a SerializedProperty using reflection
		/// </summary>
		private static System.Type GetPropertyFieldType(SerializedProperty property)
		{
			var targetObject = property.serializedObject.targetObject;
			var targetType = targetObject.GetType();
			
			// Navigate to the field through the property path
			var fieldInfo = targetType.GetField(property.name, 
				System.Reflection.BindingFlags.Instance | 
				System.Reflection.BindingFlags.Public | 
				System.Reflection.BindingFlags.NonPublic);
			
			return fieldInfo?.FieldType;
		}

		/// <summary>
		/// Get the default ServiceKitLocator in the project with smart selection logic
		/// </summary>
		private static ServiceKitLocator GetDefaultServiceKitLocator()
		{
			// PRIORITY 0A: Check ServiceKitSettings ScriptableObject first (highest priority - visible in inspector)
			var settingsDefault = ServiceKitSettings.Instance.DefaultServiceKitLocator;
			if (settingsDefault != null)
			{
				return settingsDefault;
			}

			// PRIORITY 0B: Check project settings (EditorPrefs) as fallback
			var configuredDefault = ServiceKitProjectSettings.DefaultServiceKitLocator;
			if (configuredDefault != null)
			{
				return configuredDefault;
			}

			var allLocators = AssetUtils.FindAssetsByType<ServiceKitLocator>();
			if (allLocators == null || allLocators.Count == 0) return null;

			// If only one locator, use it
			if (allLocators.Count == 1) return allLocators[0];

			// Multiple locators - use smart selection logic
			// Priority 1: Look for the package-included ServiceKit (most predictable default)
			var packageServiceKit = GetPackageIncludedServiceKit(allLocators);
			if (packageServiceKit != null)
			{
				return packageServiceKit;
			}

			// Priority 2: Look for one named "Default", "Main", or "ServiceKit" (case insensitive)
			var priorityNames = new[] { "default", "main", "servicekit", "global" };
			foreach (var priorityName in priorityNames)
			{
				var preferredLocator = allLocators.FirstOrDefault(l => 
					l.name.ToLowerInvariant().Contains(priorityName));
				if (preferredLocator != null)
				{
					return preferredLocator;
				}
			}

			// Priority 3: Use the one in the Assets root folder
			var rootLocator = allLocators.FirstOrDefault(l =>
			{
				var path = AssetDatabase.GetAssetPath(l);
				return path.StartsWith("Assets/") && !path.Substring(7).Contains('/');
			});
			if (rootLocator != null)
			{
				return rootLocator;
			}

			// Priority 4: Use alphabetically first by name for consistency
			var sortedLocators = allLocators.OrderBy(l => l.name).ToList();
			Debug.LogWarning($"[ServiceKit] Multiple ServiceKitLocators found ({allLocators.Count}). Using '{sortedLocators[0].name}' as default. " +
				$"Set explicit default in ServiceKitSettings for full control.");
			
			return sortedLocators[0];
		}

		/// <summary>
		/// Get the package-included ServiceKit locator (most predictable default)
		/// </summary>
		private static ServiceKitLocator GetPackageIncludedServiceKit(List<ServiceKitLocator> allLocators)
		{
			// Look for ServiceKitLocator that's in the package directory
			// The package is typically at Packages/com.nonatomic.servicekit/ or in Assets if imported as asset
			foreach (var locator in allLocators)
			{
				var path = AssetDatabase.GetAssetPath(locator);
				
				// Check if it's in the ServiceKit package directory
				var isInPackage = path.Contains("com.nonatomic.servicekit") || 
								  path.Contains("ServiceKit/Runtime") ||
								  path.Contains("ServiceKit\\Runtime");
				
				// Also check if it's named "ServiceKit" (the canonical package-included one)
				var isCanonicalName = locator.name.Equals("ServiceKit", StringComparison.OrdinalIgnoreCase);
				
				if (isInPackage && isCanonicalName)
				{
					return locator;
				}
			}
			
			// Fallback: just look for one named "ServiceKit" regardless of location
			return allLocators.FirstOrDefault(l => l.name.Equals("ServiceKit", StringComparison.OrdinalIgnoreCase));
		}

		/// <summary>
		/// Open or create ServiceKitSettings asset
		/// </summary>
		[MenuItem("Tools/ServiceKit/Open ServiceKit Settings")]
		public static void OpenServiceKitSettings()
		{
			var settings = ServiceKitSettings.Instance;
			if (settings.name.Contains("Runtime"))
			{
				// Runtime instance - need to create an asset
				if (EditorUtility.DisplayDialog("Create ServiceKitSettings Asset", 
					"No ServiceKitSettings asset found. Create one now?\n\n" +
					"This will make your settings persistent and visible in the inspector.", 
					"Create", "Cancel"))
				{
					var newSettings = ScriptableObjectUtils.CreateInstanceInProject<ServiceKitSettings>(
						fileName: "ServiceKitSettings",
						selectInstance: true
					);
					
					if (newSettings != null)
					{
						// Copy settings from runtime instance
						var runtimeSettings = settings;
						EditorUtility.CopySerialized(runtimeSettings, newSettings);
						EditorUtility.SetDirty(newSettings);
						AssetDatabase.SaveAssets();
						
						// Refresh the singleton to use the new asset
						ServiceKitSettings.RefreshInstance();
						
						Debug.Log($"[ServiceKit] Created ServiceKitSettings asset: {AssetDatabase.GetAssetPath(newSettings)}");
					}
				}
			}
			else
			{
				// Existing asset - just select it
				EditorGUIUtility.PingObject(settings);
				Selection.activeObject = settings;
			}
		}

		/// <summary>
		/// Create a default ServiceKitLocator if none exists
		/// </summary>
		[MenuItem("Tools/ServiceKit/Create Default ServiceKit Locator")]
		public static void CreateDefaultServiceKitLocator()
		{
			var existing = GetDefaultServiceKitLocator();
			if (existing != null)
			{
				Debug.Log($"[ServiceKit] Default ServiceKitLocator already exists: {existing.name}");
				EditorGUIUtility.PingObject(existing);
				return;
			}

			var newLocator = ScriptableObjectUtils.CreateInstanceInProject<ServiceKitLocator>(
				fileName: "Default ServiceKit",
				selectInstance: true
			);

			if (newLocator != null)
			{
				// Automatically set this as the project default if no explicit default is set
				if (!ServiceKitProjectSettings.HasDefaultServiceKitLocator)
				{
					ServiceKitProjectSettings.DefaultServiceKitLocator = newLocator;
					Debug.Log($"[ServiceKit] Created and set '{newLocator.name}' as default ServiceKitLocator in Project Settings");
				}
				else
				{
					Debug.Log($"[ServiceKit] Created default ServiceKitLocator: {newLocator.name}");
				}
			}
		}

		/// <summary>
		/// Validate the current project settings configuration
		/// </summary>
		[MenuItem("Tools/ServiceKit/Validate Configuration")]
		public static void ValidateConfiguration()
		{
			var proceed = EditorUtility.DisplayDialog(
				"Validate Configuration",
				"This will check your ServiceKit configuration and report any issues or warnings.\n\n" +
				"The validation will check:\n" +
				"• All ServiceKitLocators in the project\n" +
				"• Default ServiceKitLocator settings\n" +
				"• Priority and fallback configuration\n\n" +
				"Results will be logged to the Console.\n\n" +
				"Continue?",
				"Continue",
				"Cancel"
			);

			if (!proceed)
			{
				return;
			}

			var allLocators = AssetUtils.FindAssetsByType<ServiceKitLocator>();
			var settingsDefault = ServiceKitSettings.Instance.DefaultServiceKitLocator;
			var configuredDefault = ServiceKitProjectSettings.DefaultServiceKitLocator;

			Debug.Log("=== ServiceKit Configuration Report ===");
			
			if (allLocators == null || allLocators.Count == 0)
			{
				Debug.LogWarning("[ServiceKit] No ServiceKitLocators found in project!");
				return;
			}
			
			Debug.Log($"[ServiceKit] Found {allLocators.Count} ServiceKitLocator(s):");
			foreach (var locator in allLocators.OrderBy(l => l.name))
			{
				var path = AssetDatabase.GetAssetPath(locator);
				Debug.Log($"  • {locator.name} at {path}");
			}
			
			Debug.Log("\n=== Default ServiceKitLocator Priority ===");
			
			if (settingsDefault != null)
			{
				Debug.Log($"[ServiceKit] ✓ ServiceKitSettings Asset Default: {settingsDefault.name} (HIGHEST PRIORITY)");
			}
			else
			{
				Debug.Log("[ServiceKit] ○ No default set in ServiceKitSettings asset");
			}
			
			if (configuredDefault != null)
			{
				Debug.Log($"[ServiceKit] ✓ Project Settings Default: {configuredDefault.name} (FALLBACK)");
			}
			else
			{
				Debug.Log("[ServiceKit] ○ No default set in Project Settings");
			}
			
			var packageServiceKit = GetPackageIncludedServiceKit(allLocators);
			if (packageServiceKit != null)
			{
				Debug.Log($"[ServiceKit] ✓ Package-Included ServiceKit: {packageServiceKit.name} (CONSISTENT FALLBACK)");
			}
			else
			{
				Debug.Log("[ServiceKit] ○ No package-included ServiceKit found");
			}
			
			var finalDefault = GetDefaultServiceKitLocator();
			if (finalDefault != null)
			{
				Debug.Log($"[ServiceKit] 🎯 ACTIVE DEFAULT: {finalDefault.name}");
			}
			else
			{
				Debug.LogWarning("[ServiceKit] ⚠ No default ServiceKitLocator could be determined!");
			}
			
			Debug.Log("\n=== Recommendations ===");
			if (settingsDefault == null && configuredDefault == null)
			{
				if (packageServiceKit != null)
				{
					Debug.Log("[ServiceKit] Using package-included ServiceKit as default. For custom control, set explicit default in ServiceKitSettings asset.");
				}
				else
				{
					Debug.Log("[ServiceKit] Consider setting an explicit default in ServiceKitSettings asset (most visible) or Project Settings → ServiceKit");
				}
			}

			// Show completion dialog with summary
			var message = $"Validation Complete!\n\n" +
				$"ServiceKitLocators found: {allLocators.Count}\n" +
				$"Active default: {(finalDefault != null ? finalDefault.name : "None")}\n\n" +
				"See the Console for detailed results.";

			if (finalDefault == null)
			{
				EditorUtility.DisplayDialog("Configuration Warning", message, "OK");
			}
			else
			{
				EditorUtility.DisplayDialog("Configuration Valid", message, "OK");
			}
		}

	}
}