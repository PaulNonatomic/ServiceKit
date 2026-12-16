using System;
using System.Collections.Generic;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace Nonatomic.ServiceKit
{
	[Serializable]
	public class ServiceInfo
	{
		/// <summary>
		/// The actual service instance
		/// </summary>
		public object Service { get; set; }
		
		/// <summary>
		/// The type of the service (usually the interface type)
		/// </summary>
		public Type ServiceType { get; set; }
		
		/// <summary>
		/// Custom tags associated with this service (e.g. "ThirdParty", "Firebase", "Debug")
		/// </summary>
		public List<ServiceTag> Tags { get; set; } = new ();

		/// <summary>
		/// Handle of the scene the service belongs to: its owner's scene if it has an owner, otherwise the
		/// scene of its MonoBehaviour, or -1 for a plain C# service without an owner. Recorded at registration
		/// and refreshed from the live objects whenever the locator reads scene data (scene unload,
		/// GetServicesInScene, GetDontDestroyOnLoadServices), so a service that moves scene after registering
		/// is tracked. Available in all build targets (not just the editor) so scene-based cleanup works in
		/// player builds.
		/// </summary>
		public int SceneHandle { get; set; } = -1;

		/// <summary>
		/// Whether the service (or its owner) lives in the DontDestroyOnLoad scene. Refreshed like
		/// <see cref="SceneHandle"/>. Available in all build targets so scene-based cleanup can skip
		/// persistent services.
		/// </summary>
		public bool IsDontDestroyOnLoad { get; set; }

		/// <summary>
		/// The scene that owns this registration, or null. When it unloads, the registration is removed and
		/// the service is disposed if it is <see cref="IDisposable"/> and provides no other type.
		/// </summary>
		public Scene? OwnerScene { get; internal set; }

		/// <summary>
		/// The MonoBehaviour that owns this registration, or null. When it is destroyed, the registration is
		/// removed and the service is disposed if it is <see cref="IDisposable"/> and provides no other type.
		/// </summary>
		public MonoBehaviour OwnerBehaviour { get; internal set; }

		/// <summary>
		/// True if the registration has an owner. A plain C# service without one stays registered until it is
		/// unregistered; scene unloads never remove it.
		/// </summary>
		public bool HasOwner => OwnerScene.HasValue || !ReferenceEquals(OwnerBehaviour, null);

#if UNITY_EDITOR
		/// <summary>
		/// Editor-only debug metadata for ServiceKit Window and debugging
		/// </summary>
		public ServiceInfoDebugData DebugData { get; set; } = new();
#endif
	}

#if UNITY_EDITOR
	/// <summary>
	/// Editor-only debug information for services (used by ServiceKit Window)
	/// </summary>
	[Serializable]
	public class ServiceInfoDebugData
	{
		/// <summary>
		/// The name of the scene where the service was registered
		/// </summary>
		public string SceneName { get; set; }
		
		/// <summary>
		/// The handle of the scene (used for tracking scene unloading)
		/// </summary>
		public int SceneHandle { get; set; }
		
		/// <summary>
		/// Whether this service is in the DontDestroyOnLoad scene
		/// </summary>
		public bool IsDontDestroyOnLoad { get; set; }
		
		/// <summary>
		/// When the service was registered
		/// </summary>
		public DateTime RegisteredAt { get; set; }
		
		/// <summary>
		/// The method name that called RegisterService (uses CallerMemberName)
		/// </summary>
		public string RegisteredBy { get; set; }
		
		/// <summary>
		/// Current state of the service: "Registered" or "Ready"
		/// </summary>
		public string State { get; set; }
	}
#endif
}