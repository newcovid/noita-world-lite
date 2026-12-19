using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Threading.Tasks;
using NoitaWorld.Core.Lite;
using NoitaWorld.Core.Multiplayer;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;
using Terraria.Utilities;

namespace NoitaWorld.Content.Multiplayer;

/// <summary>The portable character owns both endpoints and the receipt. Terraria supplies the snapshot.</summary>
public sealed class SpellMoveCheckpoint : ModSystem
{
	internal sealed record CapturedRoleSave(PlayerFileData File, string Path, byte[] Vanilla, byte[] RawTags);
	private sealed record DiskHash(long Length, DateTime LastWriteUtc, DateTime CreationUtc, string Sha256);

	private static Action<PlayerFileData> _save;
	private static readonly object RoleWriteGate = new();
	private static readonly LeafTaskTracker RoleWrites = new();
	private static readonly object DiskCacheGate = new();
	private static readonly Dictionary<string, DiskHash> DiskHashes =
		new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
	[ThreadStatic] private static PlayerFileData _checkpoint;
	[ThreadStatic] private static PlayerFileData _skipArchive;
	[ThreadStatic] private static PlayerFileData _writing;
	[ThreadStatic] private static bool _written;
	[ThreadStatic] private static bool _writtenSidecar;
	[ThreadStatic] private static PlayerFileData _capturing;
	[ThreadStatic] private static CapturedRoleSave _captured;

	public override void Load()
	{
		_save = typeof(Player).GetMethod("InternalSavePlayerFile", BindingFlags.Static | BindingFlags.NonPublic)
			?.CreateDelegate<Action<PlayerFileData>>();
		On_Player.InternalSavePlayerFile += Serialize;
		On_Player.SavePlayerFile_Write += Write;
		On_Player.LoadPlayerFromStream += CheckVersion;
		On_FileUtilities.Write += WriteLocal;
	}

	public override void Unload()
	{
		DrainRoleWrites();
		On_Player.InternalSavePlayerFile -= Serialize;
		On_Player.SavePlayerFile_Write -= Write;
		On_Player.LoadPlayerFromStream -= CheckVersion;
		On_FileUtilities.Write -= WriteLocal;
		_save = null;
		lock (DiskCacheGate) DiskHashes.Clear();
	}

	public override void OnWorldUnload() => DrainRoleWrites();

	internal static bool DrainRoleWrites(TimeSpan? timeout = null) =>
		RoleWrites.Drain(timeout ?? TimeSpan.FromSeconds(5));

	internal static Task RunRoleIoLeaf(Action work) => RoleWrites.RunLeaf(work);
	internal static Task<T> RunRoleIoLeaf<T>(Func<T> work) => RoleWrites.RunLeaf(work);
	internal static T ReadRoleLocked<T>(Func<T> reader) { lock (RoleWriteGate) return reader(); }

	internal static bool TryGetCachedRoleHashes(string plrPath, out string nativeHash, out string sidecarHash)
	{
		nativeHash = sidecarHash = null;
		if (string.IsNullOrEmpty(plrPath)) return false;
		string tplrPath = Path.ChangeExtension(plrPath, ".tplr");
		return TryGetCachedFileHash(plrPath, out nativeHash) && TryGetCachedFileHash(tplrPath, out sidecarHash);
	}

	private static bool TryGetCachedFileHash(string path, out string hash)
	{
		hash = null;
		try {
			var info = new FileInfo(path);
			if (!info.Exists) return false;
			lock (DiskCacheGate) {
				if (DiskHashes.TryGetValue(path, out var entry) &&
					entry.Length == info.Length &&
					entry.LastWriteUtc == info.LastWriteTimeUtc &&
					entry.CreationUtc == info.CreationTimeUtc) {
					hash = entry.Sha256;
					return true;
				}
			}
		}
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) { }
		return false;
	}

	internal static void RememberFileHash(string path, ReadOnlySpan<byte> data)
	{
		if (string.IsNullOrEmpty(path) || data.IsEmpty) return;
		try {
			var info = new FileInfo(path);
			if (!info.Exists || info.Length != data.Length) return;
			string sha = Convert.ToHexString(SHA256.HashData(data));
			lock (DiskCacheGate)
				DiskHashes[path] = new(info.Length, info.LastWriteTimeUtc, info.CreationTimeUtc, sha);
		}
		catch (Exception ex) when (NaturalPotionRoleCheckpoint.DiskFailure(ex)) { }
	}

	internal static void InvalidateRoleHashCache(string plrPath = null)
	{
		lock (DiskCacheGate) {
			if (plrPath == null) DiskHashes.Clear();
			else {
				DiskHashes.Remove(plrPath);
				DiskHashes.Remove(Path.ChangeExtension(plrPath, ".tplr"));
			}
		}
	}

	private static void Serialize(On_Player.orig_InternalSavePlayerFile orig, PlayerFileData file)
	{
		bool capturing = ReferenceEquals(_capturing, file);
		while (true) {
			// Drain any in-flight async leaf role write outside lock(file.Player) so a newer host snapshot is never overwritten by an older leaf write.
			if (!capturing && !DrainRoleWrites())
				return;
			// Serialize host saves and spell-move checkpoints for the same character.
			lock (file.Player) {
				if (!capturing && RoleWrites.ActiveCount > 0)
					continue;
				if (!capturing)
					NetworkSpellMoves.AbortInFlightSaveForHostSave(file.Player);
				if (PotionThrowRoleEscrow.CanSerialize(file) && NaturalPotionRoleCheckpoint.CanSerialize(file) && PotionIncomingRole.CanSerialize(file) &&
					MagicStorageCoreRole.CanSerialize(file))
					PotionStorageRole.Serialize(file, () => orig(file));
				return;
			}
		}
	}

	internal static bool Available(Player player) =>
		_save != null && !Main.ServerSideCharacter && Main.ActivePlayerFileData is { ServerSideCharacter: false } file &&
		ReferenceEquals(file.Player, player) && !string.IsNullOrEmpty(file.Path);

	internal static void SavePotionRole(PlayerFileData file)
	{
		var previous = _skipArchive;
		try {
			_skipArchive = file;
			FileUtilities.ProtectedInvoke(() => _save(file));
		}
		finally {
			_skipArchive = previous;
		}
	}

	/// <summary>Capture an immutable main-thread snapshot of the role files without running synchronous disk I/O.</summary>
	internal static bool CapturePotionRole(PlayerFileData file, out CapturedRoleSave captured) =>
		CaptureRole(file, verifySpellMoveReceipt: false, out captured);

	/// <summary>Capture an immutable main-thread snapshot verifying the pending spell-move receipt without running synchronous disk I/O.</summary>
	internal static bool CaptureSpellMoveRole(PlayerFileData file, out CapturedRoleSave captured) =>
		CaptureRole(file, verifySpellMoveReceipt: true, out captured);

	private static bool CaptureRole(PlayerFileData file, bool verifySpellMoveReceipt, out CapturedRoleSave captured)
	{
		captured = null;
		if (!Program.IsMainThread || _save == null || file is not { IsCloudSave: false, ServerSideCharacter: false } ||
			string.IsNullOrEmpty(file.Path))
			return false;
		var previousCheckpoint = _checkpoint;
		var previousCapturing = _capturing;
		var previousCaptured = _captured;
		try {
			if (verifySpellMoveReceipt)
				_checkpoint = file;
			_capturing = file;
			_captured = null;
			FileUtilities.ProtectedInvoke(() => _save(file));
			captured = _captured;
			return captured != null;
		}
		finally {
			_checkpoint = previousCheckpoint;
			_capturing = previousCapturing;
			_captured = previousCaptured;
		}
	}

	/// <summary>Write a previously captured immutable role snapshot off the main thread with atomic temp-file replacement.</summary>
	internal static (string NativeHash, string SidecarHash) WriteCapturedRole(CapturedRoleSave captured)
	{
		byte[] compressed;
		using (var zipped = new MemoryStream(captured.RawTags.Length)) {
			using (var gzip = new GZipStream(zipped, CompressionMode.Compress, leaveOpen: true))
				gzip.Write(captured.RawTags, 0, captured.RawTags.Length);
			compressed = zipped.ToArray();
		}
		if (compressed.Length < 2 || compressed[0] != 31 || compressed[1] != 139)
			throw new IOException("Compressed character sidecar stream is missing the GZip header.");

		string plrPath = captured.Path;
		string tplrPath = Path.ChangeExtension(plrPath, ".tplr");
		lock (RoleWriteGate) {
			var previous = _writing;
			bool previousSidecar = _writtenSidecar;
			try {
				_writing = captured.File;
				_writtenSidecar = false;
				FileUtilities.ProtectedInvoke(() => {
					if (FileUtilities.Exists(plrPath, cloud: false))
						FileUtilities.Copy(plrPath, plrPath + ".bak", cloud: false);
					FileUtilities.WriteAllBytes(plrPath, captured.Vanilla, cloud: false);
					if (FileUtilities.Exists(tplrPath, cloud: false))
						FileUtilities.Copy(tplrPath, tplrPath + ".bak", cloud: false);
					FileUtilities.WriteAllBytes(tplrPath, compressed, cloud: false);
				});
				if (!_writtenSidecar)
					throw new IOException("Atomic character sidecar replacement did not complete.");
			}
			finally {
				_writing = previous;
				_writtenSidecar = previousSidecar;
			}
		}
		return (Convert.ToHexString(SHA256.HashData(captured.Vanilla)), Convert.ToHexString(SHA256.HashData(compressed)));
	}

	internal static bool Save()
	{
		var previousCheckpoint = _checkpoint;
		var previousSkipArchive = _skipArchive;
		_checkpoint = Main.ActivePlayerFileData;
		_skipArchive = _checkpoint;
		_written = false;
		try {
			FileUtilities.ProtectedInvoke(() => _save(_checkpoint));
			return _written;
		}
		catch (Exception ex) when (ex is not OutOfMemoryException) {
			NoitaWorldMod.Instance.Logger.Warn("Could not save the spell move.", ex);
			return _written;
		}
		finally {
			_checkpoint = previousCheckpoint;
			_skipArchive = previousSkipArchive;
		}
	}

	private static void WritePlayerFilesWithoutArchive(PlayerFileData file, byte[] vanilla, TagCompound tags)
	{
		using var zipped = new MemoryStream(4096);
		TagIO.ToStream(tags, zipped, compress: true);
		byte[] compressed = zipped.ToArray();
		if (compressed.Length < 2 || compressed[0] != 31 || compressed[1] != 139)
			throw new IOException("Compressed character sidecar stream is missing the GZip header.");

		bool cloud = file.IsCloudSave;
		string plrPath = file.Path;
		string tplrPath = Path.ChangeExtension(plrPath, ".tplr");
		if (FileUtilities.Exists(plrPath, cloud))
			FileUtilities.Copy(plrPath, plrPath + ".bak", cloud);
		FileUtilities.WriteAllBytes(plrPath, vanilla, cloud);
		if (FileUtilities.Exists(tplrPath, cloud))
			FileUtilities.Copy(tplrPath, tplrPath + ".bak", cloud);
		FileUtilities.WriteAllBytes(tplrPath, compressed, cloud);
		if (!cloud && !_writtenSidecar)
			throw new IOException("Atomic character sidecar replacement did not complete.");
	}

	private static void Write(On_Player.orig_SavePlayerFile_Write orig, PlayerFileData file, byte[] vanilla, TagCompound tags)
	{
		// Slot 58 is a network mirror. PlayerIO already serializes the real cursor in temporaryItemSlots.
		if (tags.ContainsKey("inventory"))
			tags["inventory"] = tags.GetList<TagCompound>("inventory")
				.Where(t => t.GetShort("slot") != SpellMove.Mouse || SaveFormat.NoitaItemRecord(t) == null).ToList();
		NaturalPotionRoleCheckpoint.Project(file, tags);
		PotionThrowRoleEscrow.Project(file, tags);
		PotionIncomingRole.Project(file, tags);
		PotionReclaimRole.Project(file, tags);
		PotionRoleCustodyLoad.Project(file, tags);
		PotionStorageRole.Project(file, tags);
		bool checkpoint = _checkpoint == file;
		long number = checkpoint ? file.Player.GetModPlayer<CharacterFormat>().SpellMoveNumber : 0;
		if (checkpoint && CharacterFormat.Read(tags).GetLong("spellMoveNumber") != number)
			throw new IOException("Spell move receipt is missing from the character snapshot.");
		if (ReferenceEquals(_capturing, file)) {
			using var raw = new MemoryStream(4096);
			TagIO.ToStream(tags, raw, compress: false);
			_captured = new(file, file.Path, vanilla, raw.ToArray());
			return;
		}
		bool skipArchive = ReferenceEquals(_skipArchive, file);
		var previous = _writing;
		bool previousSidecar = _writtenSidecar;
		lock (RoleWriteGate) {
			try {
				_writing = file;
				_writtenSidecar = false;
				if (skipArchive)
					WritePlayerFilesWithoutArchive(file, vanilla, tags);
				else
					orig(file, vanilla, tags);
			}
			finally {
				_writing = previous;
				_writtenSidecar = previousSidecar;
			}
		}
		if (checkpoint && file.IsCloudSave) {
			using var stream = new MemoryStream(FileUtilities.ReadAllBytes(Path.ChangeExtension(file.Path, ".tplr"), cloud: true));
			_written = CharacterFormat.Read(TagIO.FromStream(stream)).GetLong("spellMoveNumber") == number;
		}
	}

	private static void WriteLocal(On_FileUtilities.orig_Write orig, string path, byte[] data, int length, bool cloud)
	{
		bool mod = _writing != null && path == Path.ChangeExtension(_writing.Path, ".tplr");
		if (cloud || _writing == null || !mod && path != _writing.Path) {
			orig(path, data, length, cloud);
			return;
		}
		string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
		try {
			string directory = Path.GetDirectoryName(path);
			if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
			using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None)) {
				stream.Write(data, 0, length);
				stream.Flush(flushToDisk: true);
			}
			File.Move(temp, path, overwrite: true);
			RememberFileHash(path, data.AsSpan(0, length));
			if (mod) {
				_writtenSidecar = true;
				if (_writing == _checkpoint) _written = true;
			}
		}
		finally {
			if (File.Exists(temp)) File.Delete(temp);
		}
	}

	private static PlayerFileData CheckVersion(On_Player.orig_LoadPlayerFromStream orig, PlayerFileData file, byte[] vanilla, byte[] mod)
	{
		if (mod != null) {
			try {
				using var stream = new MemoryStream(mod);
				int version = CharacterFormat.Read(TagIO.FromStream(stream)).GetInt(SaveFormat.VersionKey);
				if (version > SaveFormat.Version) {
					NoitaWorldMod.Instance.Logger.Warn($"Character requires Noita World save format {version}.");
					// Status 1 is Terraria's newer-version result. Its backup recovery treats status 2 as corruption.
					file.Player = new Player { name = Path.GetFileNameWithoutExtension(file.Path), loadStatus = 1 };
					return file;
				}
			}
			catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException) {
				// Native loading diagnoses and recovers damaged files.
			}
		}
		var loaded = orig(file, vanilla, mod);
		if (!file.IsCloudSave && loaded.Player?.loadStatus == 0 && !string.IsNullOrEmpty(file.Path)) {
			if (vanilla is { Length: > 0 }) RememberFileHash(file.Path, vanilla);
			if (mod is { Length: > 0 }) RememberFileHash(Path.ChangeExtension(file.Path, ".tplr"), mod);
		}
		PotionRoleCustodyLoad.AfterNativeLoad(loaded, mod);
		PotionStorageRole.AfterNativeLoad(loaded, mod);
		MagicStorageCoreRole.AfterNativeLoad(loaded);
		return loaded;
	}
}
