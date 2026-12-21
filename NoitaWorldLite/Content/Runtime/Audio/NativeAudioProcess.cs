using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace NoitaWorld.Content.Runtime.Audio;

/// <summary>Owns one Windows audio worker. Game updates only enqueue commands and drain replies.</summary>
internal sealed class NativeAudioProcess : IDisposable
{
	internal readonly record struct Meter(int Blocks, int Audible, float Peak);
	internal readonly record struct DeviceInfo(int OutputType, int CurrentDriver, int DriverCount, int SampleRate, int Channels, string DriverName);
	internal readonly record struct MusicProperties(bool EndFast, bool NoFadeOnSameBiome, bool ForceFadeOnDifferentBiome,
		bool FadeOnDifferentBiome, float? FadeMultiplier, float? EnergyDownMultiplier);
	internal readonly record struct Reply(uint Request, string Error, Meter? Level = null, uint VoiceEnded = 0,
		float? AudibleRange = null, bool Skipped = false, float? MusicGroup = null, uint MusicReady = 0, string MusicPicked = null,
		bool MusicEnergyApplied = false, MusicProperties? MusicMeta = null, uint MusicEndFast = 0, int MusicMarkerMs = 0,
		bool MusicReverbApplied = false, uint MusicBarsReady = 0, DeviceInfo? Devices = null);

	private const int QueueCapacity = 128;
	private const string CacheFolderName = ModIdentity.AudioCacheFolder;
	private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(5);
	private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(2);
	private static int s_sweptTempDirectories;
	private readonly Channel<string> _commands = Channel.CreateBounded<string>(new BoundedChannelOptions(QueueCapacity) {
		SingleReader = true,
		SingleWriter = false,
	});
	private readonly ConcurrentQueue<Reply> _replies = new();
	private readonly CancellationTokenSource _stop = new();
	private readonly Task _run;
	private int _available;
	private int _lastRequest;

	public bool Ready => Volatile.Read(ref _available) != 0;
	public bool Finished => _run.IsCompleted;
	public bool WasReady { get; private set; }
	public int ProcessId { get; private set; }

	public NativeAudioProcess(byte[] executable, string installDir, bool measure) =>
		_run = Task.Run(() => Run(executable, installDir, measure));

	internal NativeAudioProcess() => _run = Task.CompletedTask;

	internal static bool IsValidCommandLine(string command, string arguments)
	{
		if (string.IsNullOrEmpty(command))
			return false;
		foreach (char ch in command) {
			if (ch is '\r' or '\n' or '\0' or '\t')
				return false;
		}
		if (arguments != null) {
			foreach (char ch in arguments) {
				if (ch is '\r' or '\n' or '\0')
					return false;
			}
		}
		return true;
	}

	public bool TrySend(string command, string arguments, out uint request)
	{
		if (!IsValidCommandLine(command, arguments)) {
			request = 0;
			return false;
		}
		uint id;
		do {
			id = unchecked((uint)Interlocked.Increment(ref _lastRequest));
		} while (id == 0);
		request = id;
		return Ready && _commands.Writer.TryWrite(arguments == null ? FormattableString.Invariant($"{command}\t{id}") : FormattableString.Invariant($"{command}\t{id}\t{arguments}"));
	}

	public bool TryRead(out Reply reply) => _replies.TryDequeue(out reply);

	public void Dispose()
	{
		_commands.Writer.TryComplete();
		_stop.Cancel();
		try {
			_run.Wait(250);
		}
		catch (AggregateException) { }
		// Cancel first, then dispose the token source after the background process has closed.
		_ = _run.ContinueWith(_ => _stop.Dispose(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
	}

	private async Task Run(byte[] executable, string installDir, bool measure)
	{
		string transientWorker = null;
		Process process = null;
		Task writer = null;
		Task reader = null;
		try {
			CancellationToken stopping = _stop.Token;
			(string worker, bool isTransient) = await StageCachedWorkerAsync(executable, stopping).ConfigureAwait(false);
			if (isTransient)
				transientWorker = worker;
			var start = new ProcessStartInfo(worker) {
				CreateNoWindow = true,
				UseShellExecute = false,
				RedirectStandardInput = true,
				RedirectStandardOutput = true,
				StandardInputEncoding = new UTF8Encoding(false),
				StandardOutputEncoding = new UTF8Encoding(false),
			};
			start.ArgumentList.Add(installDir);
			if (measure)
				start.ArgumentList.Add("--meter");
			process = Process.Start(start);
			ProcessId = process.Id;
			using var startup = CancellationTokenSource.CreateLinkedTokenSource(stopping);
			startup.CancelAfter(StartupTimeout);
			string ready = await process.StandardOutput.ReadLineAsync(startup.Token).ConfigureAwait(false);
			if (ready == null || !ready.StartsWith("READY\t1\t0x", StringComparison.Ordinal))
				throw new IOException($"Audio worker did not initialize ({ready ?? "no reply"}).");

			WasReady = true;
			Volatile.Write(ref _available, 1);
			writer = WriteCommands(process.StandardInput, stopping);
			reader = ReadReplies(process.StandardOutput, stopping);
			await (await Task.WhenAny(writer, reader, process.WaitForExitAsync(stopping)).ConfigureAwait(false)).ConfigureAwait(false);
			if (!stopping.IsCancellationRequested)
				_replies.Enqueue(new Reply(0, "Audio worker disconnected."));
		}
		catch (OperationCanceledException) when (_stop.IsCancellationRequested) { }
		catch (OperationCanceledException) { _replies.Enqueue(new Reply(0, "Audio worker did not respond within five seconds.")); }
		catch (Exception error) {
			_replies.Enqueue(new Reply(0, $"Audio worker unavailable: {error.Message}"));
		}
		finally {
			Volatile.Write(ref _available, 0);
			if (process != null) {
				await StopProcess(process).ConfigureAwait(false);
				await Observe(writer).ConfigureAwait(false);
				await Observe(reader).ConfigureAwait(false);
				process.Dispose();
			}
			try {
				if (transientWorker != null)
					File.Delete(transientWorker);
			}
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
		}
	}

	private static async Task<(string Path, bool IsTransient)> StageCachedWorkerAsync(byte[] executable, CancellationToken stopping)
	{
		byte[] digest = SHA256.HashData(executable);
		string hashPrefix = Convert.ToHexString(digest.AsSpan(0, 8)).ToLowerInvariant();
		string tempRoot = Path.GetTempPath();
		string cacheDir = Path.Combine(tempRoot, CacheFolderName);
		Directory.CreateDirectory(cacheDir);
		string cachedPath = Path.Combine(cacheDir, $"audio-host-{hashPrefix}.exe");

		if (Interlocked.Exchange(ref s_sweptTempDirectories, 1) == 0)
			SweepStaleAudioTempEntries(tempRoot, cacheDir, Path.GetFileName(cachedPath));

		if (MatchesExecutable(cachedPath, executable.Length, digest))
			return (cachedPath, false);

		string staging = Path.Combine(cacheDir, $"audio-host-{hashPrefix}.{Guid.NewGuid():N}.tmp");
		await File.WriteAllBytesAsync(staging, executable, stopping).ConfigureAwait(false);
		try {
			File.Move(staging, cachedPath, overwrite: true);
			return (cachedPath, false);
		}
		catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) {
			try { File.Delete(staging); }
			catch (IOException) { }
			catch (UnauthorizedAccessException) { }
			if (MatchesExecutable(cachedPath, executable.Length, digest))
				return (cachedPath, false);
			string fallback = Path.Combine(cacheDir, $"audio-host-{hashPrefix}-{Guid.NewGuid():N}.exe");
			await File.WriteAllBytesAsync(fallback, executable, stopping).ConfigureAwait(false);
			return (fallback, true);
		}
	}

	private static bool MatchesExecutable(string path, int expectedLength, byte[] expectedDigest)
	{
		try {
			using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
			if (stream.Length != expectedLength)
				return false;
			Span<byte> actual = stackalloc byte[32];
			return SHA256.HashData(stream, actual) == 32 && CryptographicOperations.FixedTimeEquals(actual, expectedDigest);
		}
		catch (IOException) { return false; }
		catch (UnauthorizedAccessException) { return false; }
	}

	private static void SweepStaleAudioTempEntries(string tempRoot, string cacheDir, string activeCachedFileName)
	{
		try {
			foreach (string dir in Directory.EnumerateDirectories(tempRoot, ModIdentity.AudioCacheGlob)) {
				if (string.Equals(Path.GetFileName(dir), CacheFolderName, StringComparison.OrdinalIgnoreCase))
					continue;
				try { Directory.Delete(dir, recursive: true); }
				catch (IOException) { }
				catch (UnauthorizedAccessException) { }
			}
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }

		try {
			foreach (string file in Directory.EnumerateFiles(cacheDir)) {
				if (string.Equals(Path.GetFileName(file), activeCachedFileName, StringComparison.OrdinalIgnoreCase))
					continue;
				try { File.Delete(file); }
				catch (IOException) { }
				catch (UnauthorizedAccessException) { }
			}
		}
		catch (IOException) { }
		catch (UnauthorizedAccessException) { }
	}

	private async Task WriteCommands(StreamWriter writer, CancellationToken stopping)
	{
		writer.NewLine = "\n";
		var reader = _commands.Reader;
		while (await reader.WaitToReadAsync(stopping).ConfigureAwait(false)) {
			while (reader.TryRead(out string command)) {
				stopping.ThrowIfCancellationRequested();
				await writer.WriteLineAsync(command.AsMemory(), stopping).ConfigureAwait(false);
			}
			await writer.FlushAsync(stopping).ConfigureAwait(false);
		}
	}

	private async Task ReadReplies(StreamReader reader, CancellationToken stopping)
	{
		while (await reader.ReadLineAsync(stopping).ConfigureAwait(false) is { } line)
			ParseReplyLine(line);
	}

	internal void ParseReplyLine(string line)
	{
		Span<Range> ranges = stackalloc Range[10];
		ReadOnlySpan<char> span = line.AsSpan();
		int count = span.Split(ranges, '\t');
		if (count < 2 || count == ranges.Length ||
			!uint.TryParse(span[ranges[1]], NumberStyles.None, CultureInfo.InvariantCulture, out uint request))
			throw new IOException("Invalid audio worker reply.");
		ReadOnlySpan<char> tag = span[ranges[0]];
		if (count == 2) {
			if (tag.SequenceEqual("VOICE_END") && request > 0) {
				_replies.Enqueue(new Reply(0, null, VoiceEnded: request));
				return;
			}
			if (tag.SequenceEqual("MUSIC_READY") && request > 0) {
				_replies.Enqueue(new Reply(0, null, MusicReady: request));
				return;
			}
			if (tag.SequenceEqual("OK")) {
				_replies.Enqueue(new Reply(request, null));
				return;
			}
			if (tag.SequenceEqual("SKIP")) {
				_replies.Enqueue(new Reply(request, null, Skipped: true));
				return;
			}
			if (tag.SequenceEqual("MUSIC_ENERGY")) {
				_replies.Enqueue(new Reply(request, null, MusicEnergyApplied: true));
				return;
			}
			if (tag.SequenceEqual("MUSIC_BARS_READY") && request > 0) {
				_replies.Enqueue(new Reply(0, null, MusicBarsReady: request));
				return;
			}
			if (tag.SequenceEqual("MUSIC_REVERB_APPLIED")) {
				_replies.Enqueue(new Reply(request, null, MusicReverbApplied: true));
				return;
			}
		}
		else if (count == 3) {
			ReadOnlySpan<char> arg2 = span[ranges[2]];
			if (tag.SequenceEqual("MUSIC_GROUP") &&
				float.TryParse(arg2, NumberStyles.Float, CultureInfo.InvariantCulture, out float group) && float.IsFinite(group)) {
				_replies.Enqueue(new Reply(request, null, MusicGroup: group));
				return;
			}
			if (tag.SequenceEqual("MUSIC_PICKED")) {
				_replies.Enqueue(new Reply(request, null, MusicPicked: arg2.ToString()));
				return;
			}
			if (tag.SequenceEqual("MUSIC_END_FAST") && request > 0 &&
				int.TryParse(arg2, NumberStyles.None, CultureInfo.InvariantCulture, out int markerMs)) {
				_replies.Enqueue(new Reply(0, null, MusicEndFast: request, MusicMarkerMs: markerMs));
				return;
			}
			if (tag.SequenceEqual("LOOP_RANGE") &&
				float.TryParse(arg2, NumberStyles.Float, CultureInfo.InvariantCulture, out float range) && float.IsFinite(range) && range > 0) {
				_replies.Enqueue(new Reply(request, null, AudibleRange: range));
				return;
			}
		}
		else if (count == 4 && tag.SequenceEqual("ERROR")) {
			_replies.Enqueue(new Reply(request, $"Audio event failed ({span[ranges[2]].ToString()}, {span[ranges[3]].ToString()})."));
			return;
		}
		else if (count == 5 && tag.SequenceEqual("METER") &&
			int.TryParse(span[ranges[2]], NumberStyles.None, CultureInfo.InvariantCulture, out int n) &&
			int.TryParse(span[ranges[3]], NumberStyles.None, CultureInfo.InvariantCulture, out int audibleBlocks) &&
			float.TryParse(span[ranges[4]], NumberStyles.Float, CultureInfo.InvariantCulture, out float max) && float.IsFinite(max)) {
			_replies.Enqueue(new Reply(request, null, new Meter(n, audibleBlocks, max)));
			return;
		}
		else if (count == 8 && tag.SequenceEqual("MUSIC_META") && request > 0) {
			ReadOnlySpan<char> f2 = span[ranges[2]], f3 = span[ranges[3]], f4 = span[ranges[4]], f5 = span[ranges[5]];
			if ((f2 is "0" or "1") && (f3 is "0" or "1") && (f4 is "0" or "1") && (f5 is "0" or "1")) {
				_replies.Enqueue(new Reply(request, null, MusicMeta: new(f2[0] == '1', f3[0] == '1', f4[0] == '1',
					f5[0] == '1', ReadMusicMultiplier(span[ranges[6]]), ReadMusicMultiplier(span[ranges[7]]))));
				return;
			}
		}
		else if (count == 8 && tag.SequenceEqual("DEVICES") &&
			int.TryParse(span[ranges[2]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedOut) &&
			int.TryParse(span[ranges[3]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCur) &&
			int.TryParse(span[ranges[4]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedCount) &&
			int.TryParse(span[ranges[5]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedRate) &&
			int.TryParse(span[ranges[6]], NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedChans)) {
			_replies.Enqueue(new Reply(request, null, Devices: new DeviceInfo(parsedOut, parsedCur, parsedCount, parsedRate, parsedChans, span[ranges[7]].ToString())));
			return;
		}
		throw new IOException("Invalid audio worker reply.");
	}

	private static float? ReadMusicMultiplier(ReadOnlySpan<char> value) =>
		float.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out float parsed) &&
		float.IsFinite(parsed) && parsed >= 0 ? parsed : null;

	private async Task StopProcess(Process process)
	{
		_stop.Cancel();
		try {
			process.StandardInput.BaseStream.Dispose();
		}
		catch (IOException) { }
		catch (InvalidOperationException) { }
		try {
			await process.WaitForExitAsync().WaitAsync(ShutdownTimeout).ConfigureAwait(false);
		}
		catch (TimeoutException) {
			try {
				process.Kill();
				await process.WaitForExitAsync().WaitAsync(ShutdownTimeout).ConfigureAwait(false);
			}
			catch (InvalidOperationException) { }
			catch (System.ComponentModel.Win32Exception) { }
			catch (TimeoutException) { }
		}
		catch (InvalidOperationException) { }
	}

	private static async Task Observe(Task task)
	{
		if (task == null)
			return;
		try { await task.WaitAsync(ShutdownTimeout).ConfigureAwait(false); }
		catch (OperationCanceledException) { }
		catch (IOException) { }
		catch (ObjectDisposedException) { }
		catch (TimeoutException) { }
	}
}
