using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ReLogic.Content;
using ReLogic.Content.Sources;
using Terraria;
using Terraria.ModLoader;

namespace NoitaWorld.Content.Creatures;

/// <summary>Expose images from the installed Noita archive through tML's native boss head asset loader.</summary>
internal sealed class LiteBossHeadContent(IContentSource packaged) : IContentSource
{
	private const string Directory = "Content/Creatures/BossHeads/";
	private volatile IReadOnlyDictionary<string, byte[]> _images = new Dictionary<string, byte[]>();

	internal void Register(Mod mod, IEnumerable<LiteEnemyRegistry.Enemy> enemies)
	{
		var bosses = enemies.Where(enemy => enemy.Entry.Boss).ToArray();
		// Publish the complete set before AddBossHeadTexture can queue any asset reads.
		_images = bosses.ToDictionary(Key, enemy => Main.dedServ ? null :
			(enemy.Icon() ?? throw new InvalidOperationException($"Missing Noita boss icon: {enemy.Entry.Id}")).Upscale(2).Encode());
		foreach (var boss in bosses)
			mod.AddBossHeadTexture(mod.Name + "/" + Key(boss), boss.NpcType);
	}

	private static string Key(LiteEnemyRegistry.Enemy enemy) => Directory + enemy.Entry.Id;

	public IContentValidator ContentValidator { get => packaged.ContentValidator; set => packaged.ContentValidator = value; }
	public RejectedAssetCollection Rejections => packaged.Rejections;
	public IEnumerable<string> EnumerateAssets() => packaged.EnumerateAssets().Concat(_images.Keys.Select(path => path + ".png"));
	public string GetExtension(string assetName) =>
		_images.ContainsKey(assetName.Replace('\\', '/')) ? ".png" : packaged.GetExtension(assetName);

	public Stream OpenStream(string fullAssetName)
	{
		string path = fullAssetName.Replace('\\', '/');
		if (path.EndsWith(".png", StringComparison.Ordinal) &&
			_images.TryGetValue(path[..^4], out byte[] image) && image != null)
			return new MemoryStream(image, writable: false);
		return packaged.OpenStream(fullAssetName);
	}
}
