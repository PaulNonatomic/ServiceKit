using UnityEngine;

namespace Nonatomic.ServiceKit.Tests.PlayMode
{
	/// <summary>
	/// A component with an empty locator field, for the editor auto-assignment tests. It lives in this runtime
	/// assembly, in its own file, because Unity only adds and saves components whose script is not editor-only.
	/// </summary>
	public class LocatorFieldHolder : MonoBehaviour
	{
		public ServiceKitLocator Locator;
	}
}
