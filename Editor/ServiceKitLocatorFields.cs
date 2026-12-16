using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using Object = UnityEngine.Object;

namespace Nonatomic.ServiceKit.Editor
{
	/// <summary>
	/// Finds and fills the serialized ServiceKitLocator fields of components for the auto-assignment passes.
	/// Which component types have such a field is worked out once per domain reload, so a pass only visits those
	/// components and only reads those fields, instead of walking every serialized property of every
	/// MonoBehaviour. Editor main thread only.
	/// </summary>
	internal static class ServiceKitLocatorFields
	{
		private const BindingFlags DeclaredInstanceFields =
			BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		private static readonly Dictionary<Type, string[]> _fieldNamesByType = new Dictionary<Type, string[]>();
		private static Type[] _componentTypes;

		/// <summary>
		/// Concrete MonoBehaviour types with at least one serialized ServiceKitLocator field. Searching by these
		/// finds every component a pass could change, and no others.
		/// </summary>
		public static IReadOnlyList<Type> ComponentTypes => _componentTypes ??= FindComponentTypes();

		/// <summary>
		/// Assigns <paramref name="locator"/> to every empty serialized ServiceKitLocator field of
		/// <paramref name="component"/>. Returns true if it changed anything.
		/// </summary>
		public static bool AssignEmptyFields(Object component, ServiceKitLocator locator)
		{
			var fieldNames = GetFieldNames(component.GetType());
			if (fieldNames.Length == 0) return false;

			var serializedObject = new SerializedObject(component);
			var changed = false;

			foreach (var fieldName in fieldNames)
			{
				var property = serializedObject.FindProperty(fieldName);
				if (property == null || property.objectReferenceValue != null) continue;

				property.objectReferenceValue = locator;
				changed = true;
			}

			if (changed)
			{
				serializedObject.ApplyModifiedProperties();
			}

			return changed;
		}

		/// <summary>
		/// Saves the given assets, and only those: other unsaved changes in the project stay unsaved.
		/// </summary>
		public static void SaveAssets(IEnumerable<string> assetPaths)
		{
			foreach (var assetPath in assetPaths)
			{
				AssetDatabase.SaveAssetIfDirty(AssetDatabase.GUIDFromAssetPath(assetPath));
			}
		}

		private static Type[] FindComponentTypes()
		{
			return TypeCache.GetTypesDerivedFrom<MonoBehaviour>()
				.Where(type => !type.IsAbstract && !type.ContainsGenericParameters)
				.Where(type => GetFieldNames(type).Length > 0)
				.ToArray();
		}

		private static string[] GetFieldNames(Type type)
		{
			if (_fieldNamesByType.TryGetValue(type, out var fieldNames)) return fieldNames;

			fieldNames = FindFieldNames(type);
			_fieldNamesByType[type] = fieldNames;
			return fieldNames;
		}

		// The fields Unity serializes and shows: public or [SerializeField], not [NonSerialized], readonly or
		// [HideInInspector], declared on the type or any base class below MonoBehaviour.
		private static string[] FindFieldNames(Type type)
		{
			var fieldNames = new List<string>();

			for (var current = type; current != null && current != typeof(MonoBehaviour); current = current.BaseType)
			{
				foreach (var field in current.GetFields(DeclaredInstanceFields))
				{
					if (field.FieldType != typeof(ServiceKitLocator)) continue;
					if (!IsSerializedAndVisible(field)) continue;

					fieldNames.Add(field.Name);
				}
			}

			return fieldNames.ToArray();
		}

		private static bool IsSerializedAndVisible(FieldInfo field)
		{
			if (field.IsInitOnly) return false;
			if (field.IsDefined(typeof(NonSerializedAttribute), false)) return false;
			if (field.IsDefined(typeof(HideInInspector), false)) return false;

			return field.IsPublic || field.IsDefined(typeof(SerializeField), false);
		}
	}
}
