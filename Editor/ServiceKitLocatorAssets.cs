using System.Collections.Generic;
using Nonatomic.ServiceKit.Editor.Utils;

namespace Nonatomic.ServiceKit.Editor
{
	/// <summary>
	/// Finds the locator assets the editor may choose by itself, as the default that empty locator fields are
	/// filled with.
	/// </summary>
	internal static class ServiceKitLocatorAssets
	{
		/// <summary>
		/// Every locator asset except scoped ones. A <see cref="ScopedServiceKitLocator"/> is opt-in and belongs
		/// to one scope, so it is assigned by hand, never picked as the project default.
		/// </summary>
		public static List<ServiceKitLocator> FindDefaultCandidates()
		{
			var locators = AssetUtils.FindAssetsByType<ServiceKitLocator>();
			locators.RemoveAll(locator => locator is ScopedServiceKitLocator);
			return locators;
		}
	}
}
