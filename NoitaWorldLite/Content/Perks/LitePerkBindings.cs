using System;
using System.Collections.Generic;
using System.Linq;
using Terraria.GameInput;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Perks;

/// <summary>Enrols new keyboard defaults in profiles saved before the mod's bindings existed.</summary>
public sealed class LitePerkBindings : ModSystem
{
	private static readonly Dictionary<string, string> Defaults = new(StringComparer.Ordinal);
	private PlayerInputProfile _observedProfile;

	internal static ModKeybind Register(Mod mod, string name, string key)
	{
		ModKeybind binding = KeybindLoader.RegisterKeybind(mod, name, key);
		Defaults[$"{mod.Name}/{name}"] = key;
		return binding;
	}

	public override void PostUpdateInput()
	{
		// tML reloads input profiles on the first input update after mods load.
		if (PlayerInput.CurrentProfile is not { } current || ReferenceEquals(_observedProfile, current)) return;
		_observedProfile = current;
		string marker = $"{Mod.Name}/_SeededKeyboardDefaults";
		bool changed = false;
		foreach (var profile in PlayerInput.Profiles.Values) {
			if (!profile.InputModes.TryGetValue(InputMode.Keyboard, out var keyboard)) continue;
			// tML drops empty known bindings on save, so its preserved unknown preferences carry our enrolment marker.
			var seeded = keyboard.UnloadedModKeyStatus.TryGetValue(marker, out var known)
				? known.ToHashSet(StringComparer.Ordinal) : new HashSet<string>(StringComparer.Ordinal);
			int previous = seeded.Count;
			foreach (var (action, key) in Defaults) {
				if (!keyboard.KeyStatus.TryGetValue(action, out var assigned) || !seeded.Add(action)) continue;
				if (assigned.Count == 0) assigned.Add(key);
			}
			if (seeded.Count == previous) continue;
			keyboard.UnloadedModKeyStatus[marker] = seeded.Order(StringComparer.Ordinal).ToList();
			changed = true;
		}
		if (changed) PlayerInput.Save();
	}

	public override void Unload()
	{
		Defaults.Clear();
		_observedProfile = null;
	}
}
