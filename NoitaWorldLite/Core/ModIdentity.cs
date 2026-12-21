namespace NoitaWorld;

/// <summary>
/// Compile-time mod identity constants. Keeps shared source files free of hardcoded
/// mod names and localization prefixes across NoitaWorld and NoitaWorldLite.
/// </summary>
public static class ModIdentity
{
	public const string ModName = "NoitaWorldLite";
	public const string LocalizationPrefix = "Mods.NoitaWorldLite.";
	public const string LivePrefix = "NoitaWorldLiteLive.";
	public const string AudioCacheFolder = ModName + "-audio-cache";
	public const string AudioCacheGlob = ModName + "-audio-*";
	public const string UiStateFileName = ModName + "_UiState.json";
}
