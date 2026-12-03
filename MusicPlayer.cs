using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Tundy;

/// <param name="SpotifyId">Set for Spotify links; the song is then looked up on YouTube.</param>
public sealed record SongRequest(string Url, string Sender, string? SpotifyId = null)
{
    public Guid Id { get; } = Guid.NewGuid();

    /// <summary>Spotify details already known (from a playlist), so they don't have to be looked up again.</summary>
    public SpotifyTrack? Track { get; init; }

    /// <summary>Name of the playlist this song came from, if any.</summary>
    public string? Playlist { get; init; }
    public DateTime RequestedAt { get; } = DateTime.Now;

    /// <summary>The song's name once it's known (looked up in the background, or from the download).</summary>
    public string? Title { get; set; }

    public string Display => Title ?? (Track != null ? Track.Display : SpotifyId != null ? $"Spotify track {SpotifyId}" : Url);

    /// <summary>The song's length in seconds once it's known (from the lookup, the playlist or Spotify).</summary>
    public int? Seconds { get; set; }

    public int? KnownSeconds => Seconds ?? Track?.DurationSeconds;

    /// <summary>The YouTube video the song comes from (for Spotify links, the matched one once it's found), for its cover.</summary>
    public string? VideoId { get; set; }

    public string? CoverId => VideoId ?? RetryPolicy.YouTubeId(Url);

    /// <summary>The requester as the game sent it, for replying by tell (null for songs you added yourself).</summary>
    public byte[]? EncodedSender { get; init; }
}

/// <param name="ScdPath">Game sound file for sharing through Lightless, or null if not shared.</param>
public sealed record Track(string File, string Title, SongRequest Request, string? ScdPath = null)
{
    /// <summary>How much this song is turned up or down to even out song volume (dB, 0 = as it is).</summary>
    public double GainDb { get; init; }
}

public sealed record HistoryEntry(string Title, SongRequest Request, DateTime PlayedAt);

/// <summary>Downloads requests in order and plays them one after another.</summary>
public sealed class MusicPlayer : IDisposable
{
    private const int MaxHistory = 500;

    private readonly YtDlp ytDlp;
    private readonly SongSharer sharer;
    private readonly string cacheDir;
    private readonly SongLibrary library;

    /// <summary>Saved songs, for the Settings tab (size, clear).</summary>
    public SongLibrary Library => library;
    private volatile bool skipRequested;
    private readonly Configuration config;
    private readonly Action<string> notify;
    private readonly Action<SongRequest, string, bool> onFailed; // request, reason, whether retrying could help

    private readonly object queueLock = new();
    private readonly List<SongRequest> queue = new();
    private readonly List<HistoryEntry> history = new();
    private readonly SemaphoreSlim signal = new(0);
    private readonly CancellationTokenSource cts = new();

    // The song after the current one is downloaded while the current one plays.
    private SongRequest? prefetchReq;
    private Task<Track?>? prefetchTask;
    private CancellationTokenSource? prefetchCts;

    private readonly object playLock = new();
    private WaveOutEvent? output;
    private VolumeSampleProvider? volume; // Tundy-only volume (never the device/session volume)
    private MediaFoundationReader? reader;

    public Track? Current { get; private set; }

    /// <summary>Raised (on a background thread) when a song starts playing.</summary>
    public event Action<Track>? TrackStarted;
    public SongRequest? Downloading { get; private set; }

    /// <summary>True while the current song is being played for other players through Lightless.</summary>
    public bool CurrentIsShared => Current?.ScdPath != null;

    /// <summary>True between applying a shared song and it starting (waiting for Lightless to sync).</summary>
    public bool WaitingForSync { get; private set; }

    public MusicPlayer(YtDlp ytDlp, SongSharer sharer, string cacheDir, Configuration config, Action<string> notify, Action<SongRequest, string, bool> onFailed)
    {
        this.ytDlp = ytDlp;
        this.sharer = sharer;
        this.cacheDir = cacheDir;
        library = new SongLibrary(Path.Combine(Path.GetDirectoryName(cacheDir)!, "library"), config);
        this.config = config;
        this.notify = notify;
        this.onFailed = onFailed;

        // Clear leftovers from previous sessions.
        try { if (Directory.Exists(cacheDir)) Directory.Delete(cacheDir, true); } catch { /* ignored */ }
        Directory.CreateDirectory(cacheDir);

        Task.Run(() => LoopAsync(cts.Token));
    }

    // ------------------------------------------------------------------ queue state

    public SongRequest[] QueueSnapshot()
    {
        lock (queueLock) return queue.ToArray();
    }

    /// <summary>The prefetched song that plays next, and whether its download has finished.</summary>
    public (SongRequest? Request, bool Ready) UpNext
    {
        get
        {
            lock (queueLock) return (prefetchReq, prefetchTask?.IsCompletedSuccessfully == true && prefetchTask.Result != null);
        }
    }

    public HistoryEntry[] HistorySnapshot()
    {
        lock (queueLock) return history.AsEnumerable().Reverse().ToArray();
    }

    /// <summary>Songs waiting, including the one being downloaded and the prefetched one.</summary>
    public int PendingCount
    {
        get
        {
            lock (queueLock) return queue.Count + (prefetchReq != null ? 1 : 0) + (Downloading != null ? 1 : 0);
        }
    }

    // ------------------------------------------------------------------ queue control

    /// <param name="force">Ignore the queue length limit (used for your own manual adds).</param>
    public bool TryEnqueue(SongRequest req, bool force = false)
    {
        lock (queueLock)
        {
            var size = queue.Count + (prefetchReq != null ? 1 : 0) + (Downloading != null ? 1 : 0) + (Current != null ? 1 : 0);
            if (!force && size >= config.MaxQueueLength)
                return false;

            queue.Add(req);
            if (Current != null && prefetchTask == null)
                StartPrefetchLocked();
        }
        signal.Release();
        LookUpTitle(req);
        return true;
    }

    // At most two name lookups at once, so a big playlist doesn't start dozens of yt-dlp processes.
    private readonly SemaphoreSlim titleLookups = new(2);

    /// <summary>
    /// A song's name and length: from Spotify for a Spotify track, else from YouTube (at most two lookups at once).
    /// Used for the queue and for requests waiting for approval. Throws if it can't be read.
    /// </summary>
    public async Task<(string? Title, int? Seconds)> LookUpAsync(string url, string? spotifyId, Func<bool>? stillNeeded = null)
    {
        await titleLookups.WaitAsync();
        try
        {
            if (stillNeeded != null && !stillNeeded()) return (null, null);
            if (spotifyId != null)
            {
                var t = await SpotifyResolver.GetTrackAsync(await SpotifyResolver.ResolveIdAsync(spotifyId, default), default);
                return (t.Display, t.DurationSeconds);
            }
            var info = await ytDlp.GetInfoAsync(url, default);
            return (info?.DisplayTitle, info?.Seconds);
        }
        finally { titleLookups.Release(); }
    }

    /// <summary>Finds the song's name in the background so the queue shows it instead of the link.</summary>
    private void LookUpTitle(SongRequest req)
    {
        if ((req.Title != null && req.KnownSeconds != null) || req.Track != null) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // (Skipped if the download got there first.)
                var (title, seconds) = await LookUpAsync(req.Url, req.SpotifyId, () => req.Title == null || req.KnownSeconds == null);
                if (!string.IsNullOrWhiteSpace(title)) req.Title ??= title;
                req.Seconds ??= seconds;
            }
            catch (Exception ex) { Plugin.Log.Debug(ex, $"Couldn't look up the name of {req.Url}"); }
        });
    }

    public void Remove(Guid id)
    {
        lock (queueLock)
        {
            if (prefetchReq?.Id == id)
            {
                CancelPrefetchLocked(requeue: false);
                if (Current != null) StartPrefetchLocked();
                return;
            }
            queue.RemoveAll(r => r.Id == id);
        }
    }

    /// <summary>
    /// The whole queue in play order: the song being prepared to play next (downloaded and converted early, while
    /// the current one plays) first, then the rest.
    /// </summary>
    public (SongRequest Request, bool IsNext)[] FullQueue()
    {
        lock (queueLock)
        {
            var list = new List<(SongRequest, bool)>();
            if (prefetchReq != null) list.Add((prefetchReq, true));
            list.AddRange(queue.Select(r => (r, false)));
            return list.ToArray();
        }
    }

    /// <summary>
    /// Changes the play order (prepared song included). If a different song ends up first, the early preparation
    /// of the old first song is dropped and the new first one is prepared instead.
    /// </summary>
    private void ReorderLocked(Func<List<SongRequest>, List<SongRequest>> change)
    {
        var all = new List<SongRequest>();
        if (prefetchReq != null) all.Add(prefetchReq);
        all.AddRange(queue);
        var reordered = change(all);

        if (prefetchReq != null && (reordered.Count == 0 || reordered[0].Id != prefetchReq.Id))
        {
            CancelPrefetchLocked(requeue: false);
            queue.Clear();
            queue.AddRange(reordered);
            if (Current != null) StartPrefetchLocked();
        }
        else
        {
            queue.Clear();
            queue.AddRange(prefetchReq != null ? reordered.Skip(1) : reordered);
        }
    }

    /// <summary>Moves a song up (negative) or down (positive) in the play order.</summary>
    public void Move(Guid id, int delta)
    {
        lock (queueLock)
        {
            ReorderLocked(all =>
            {
                var i = all.FindIndex(r => r.Id == id);
                var j = Math.Clamp(i + delta, 0, all.Count - 1);
                if (i < 0 || i == j) return all;
                var item = all[i];
                all.RemoveAt(i);
                all.Insert(j, item);
                return all;
            });
        }
    }

    /// <summary>Stops the current song and plays this queued or history song right away.</summary>
    public void PlayNow(SongRequest req)
    {
        lock (queueLock)
        {
            // Already prepared to play next: just skip to it.
            if (prefetchReq?.Id != req.Id)
            {
                CancelPrefetchLocked(requeue: true);
                queue.RemoveAll(r => r.Id == req.Id);
                queue.Insert(0, req);
            }
        }
        signal.Release();
        LookUpTitle(req);
        Skip();
    }

    // Requests removed while they were downloading (with nothing playing): dropped when the download finishes.
    private readonly HashSet<Guid> dropped = new();

    /// <summary>
    /// Removes every waiting song that matches (the queue, the one prepared to play next, and the one downloading
    /// when nothing plays). Doesn't touch the song playing now. Returns how many were removed. Used by !skipall.
    /// </summary>
    public int RemoveWhere(Func<SongRequest, bool> match)
    {
        lock (queueLock)
        {
            var n = queue.RemoveAll(r => match(r));
            if (prefetchReq != null && match(prefetchReq))
            {
                CancelPrefetchLocked(requeue: false);
                n++;
                if (Current != null) StartPrefetchLocked();
            }
            if (Downloading != null && match(Downloading) && dropped.Add(Downloading.Id)) n++;
            return n;
        }
    }

    /// <summary>The song being shared that's still waiting for Lightless to sync (it isn't Current yet).</summary>
    public Track? Syncing { get; private set; }

    /// <summary>Puts a song first in the queue (after the current one), ignoring the queue limit. Used by Retry.</summary>
    public void EnqueueNext(SongRequest req)
    {
        lock (queueLock)
            ReorderLocked(all =>
            {
                all.Insert(0, req);
                return all;
            });
        signal.Release();
        LookUpTitle(req);
    }

    public void Shuffle()
    {
        lock (queueLock)
            ReorderLocked(all => all.OrderBy(_ => Random.Shared.Next()).ToList());
    }

    public void ClearQueue()
    {
        lock (queueLock)
        {
            queue.Clear();
            CancelPrefetchLocked(requeue: false);
        }
    }

    public void ClearHistory()
    {
        lock (queueLock) history.Clear();
    }

    private void StartPrefetchLocked()
    {
        if (queue.Count == 0) return;
        var next = queue[0];
        queue.RemoveAt(0);
        prefetchReq = next;
        prefetchCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
        prefetchTask = DownloadAsync(next, prefetchCts.Token);
    }

    private void CancelPrefetchLocked(bool requeue)
    {
        if (prefetchReq == null) return;
        if (requeue) queue.Insert(0, prefetchReq);

        var task = prefetchTask;
        prefetchCts?.Cancel();
        _ = task?.ContinueWith(t =>
        {
            if (!t.IsCompletedSuccessfully || t.Result == null) return;
            if (!library.Contains(t.Result.File)) DeleteFile(t.Result.File);
            if (t.Result.ScdPath != null) DeleteFile(t.Result.ScdPath); // its converted copy for sharing
        });

        prefetchReq = null;
        prefetchTask = null;
        prefetchCts = null;
    }

    // ------------------------------------------------------------------ playback control

    public void Skip()
    {
        lock (playLock)
        {
            if (Current == null && !WaitingForSync) return;
            skipRequested = true;
            output?.Stop(); // triggers PlaybackStopped -> next track
        }
    }

    public void Stop()
    {
        ClearQueue();
        Skip();
    }

    public TimeSpan Position
    {
        get { lock (playLock) return reader?.CurrentTime ?? TimeSpan.Zero; }
    }

    public TimeSpan Duration
    {
        get { lock (playLock) return reader?.TotalTime ?? TimeSpan.Zero; }
    }

    public void Seek(TimeSpan to)
    {
        lock (playLock)
        {
            if (reader == null) return;
            var max = reader.TotalTime - TimeSpan.FromMilliseconds(250);
            reader.CurrentTime = to < TimeSpan.Zero ? TimeSpan.Zero : to > max ? max : to;
        }
    }

    public void ApplyVolume()
    {
        lock (playLock)
            if (volume != null)
                volume.Volume = VolumeFor(Current);
    }

    /// <summary>Tundy's own playback volume. While a song is shared, its in-game copy is what you hear instead.
    /// The song's own adjustment from evening out song volume is included (it was measured so it never clips).</summary>
    private float VolumeFor(Track? track) =>
        config.Muted || (track?.ScdPath != null && config.ShareSilenceLocal) ? 0f
        : Math.Clamp(config.Volume, 0f, 1f) * (track is { GainDb: not 0 } && config.EvenOutVolume ? (float)Math.Pow(10, track.GainDb / 20) : 1f);

    /// <summary>
    /// Older versions set WaveOutEvent.Volume, which in Windows changes the volume of the whole game process
    /// (and Windows remembers it). Put it back to full so in-game audio works again.
    /// </summary>
    /// <param name="force">Always reset to 100%. Otherwise only when it's (almost) silent.</param>
    public static void RestoreGameVolume(bool force)
    {
        try
        {
            using var probe = new WaveOutEvent();
            probe.Init(new SilenceProvider(new WaveFormat(44100, 16, 2)));
            if (force || probe.Volume < 0.05f)
            {
                Plugin.Log.Information($"Restoring game audio volume (was {probe.Volume:P0})");
                probe.Volume = 1f;
            }
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, "Could not restore game audio volume");
        }
    }

    // ------------------------------------------------------------------ worker

    private async Task LoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                Track? track = null;
                Task<Track?>? ready;
                lock (queueLock) ready = prefetchTask;

                if (ready != null)
                {
                    track = await ready;
                    lock (queueLock)
                    {
                        // Only take it if it wasn't cancelled/replaced meanwhile.
                        if (prefetchTask == ready)
                        {
                            prefetchReq = null;
                            prefetchTask = null;
                            prefetchCts = null;
                        }
                        else
                        {
                            track = null;
                        }
                    }
                }
                else
                {
                    SongRequest? req = null;
                    lock (queueLock)
                    {
                        if (queue.Count > 0)
                        {
                            req = queue[0];
                            queue.RemoveAt(0);
                            Downloading = req;
                        }
                    }

                    if (req == null)
                    {
                        await signal.WaitAsync(ct);
                        continue;
                    }

                    try { track = await DownloadAsync(req, ct); }
                    finally { lock (queueLock) Downloading = null; }

                    // Removed while downloading (!skipall): don't play it.
                    bool drop;
                    lock (queueLock) drop = dropped.Remove(req.Id);
                    if (drop && track != null)
                    {
                        if (!library.Contains(track.File)) DeleteFile(track.File);
                        if (track.ScdPath != null) DeleteFile(track.ScdPath);
                        track = null;
                    }
                }

                if (track == null) continue;

                var playTask = PlayAsync(track, ct);
                lock (queueLock)
                    if (prefetchTask == null)
                        StartPrefetchLocked();

                await playTask;
                // Saved songs stay for instant replays (the library trims itself); other downloads are removed.
                if (config.DeleteAfterPlay && !library.Contains(track.File)) DeleteFile(track.File);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                Plugin.Log.Error(ex, "Music loop error");
            }
        }
    }

    private async Task<Track?> DownloadAsync(SongRequest req, CancellationToken ct)
    {
        try
        {
            var target = req.Url;
            string? spotifyName = null;
            if (req.SpotifyId != null)
            {
                var track = req.Track ?? await SpotifyResolver.GetTrackAsync(await SpotifyResolver.ResolveIdAsync(req.SpotifyId, ct), ct);
                var match = await SongMatcher.FindAsync(track, ytDlp, config.MaxDurationSeconds, ct,
                    s => Plugin.Log.Information($"Spotify match: {s}"));
                Plugin.Log.Information($"Spotify \"{track.Display}\" -> {match.VideoTitle} ({match.Url}, score {match.Score:F0})");
                target = match.Url;
                spotifyName = track.Display; // show Spotify's own "Artist - Title", not the YouTube video's title
            }

            req.VideoId ??= RetryPolicy.YouTubeId(target);
            var (file, downloadedTitle) = await DownloadWithRetriesAsync(req, target, ct);
            var title = spotifyName ?? downloadedTitle;
            req.Title = title;

            // Some of YouTube's m4a files read as silent in Windows' decoder; this fixes them (also saved copies).
            try
            {
                if (Mp4Fix.StripEditLists(file) > 0)
                    Plugin.Log.Information($"Fixed \"{title}\" so Windows can decode it (removed its edit list)");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Plugin.Log.Debug(ex, $"Couldn't check {file} for edit lists");
            }

            // Even out song volume: how loud is this one? Needs no ffmpeg, and runs while the shared copy's Opus audio
            // downloads (decoding the song takes a second or two).
            var gainTask = config.EvenOutVolume
                ? Task.Run(() =>
                {
                    try
                    {
                        var g = Loudness.GainDbFor(file, ct);
                        Plugin.Log.Information($"Evening out \"{title}\": {(g > 0 ? "+" : "")}{g:0.0} dB");
                        return g;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Plugin.Log.Debug(ex, $"Couldn't measure how loud \"{title}\" is; it plays as it is");
                        return 0d;
                    }
                }, ct)
                : Task.FromResult(0d);
            double gainDb = 0;

            string? scd = null;
            if (sharer.CanShare)
            {
                // Shared as music-mod music: YouTube's Opus audio sounds a bit better than its AAC at the same size, and
                // ffmpeg converts it anyway. Your own player keeps the AAC file (Windows can't play Opus).
                string? opus = null;
                if (config.SharePreferOpus && RetryPolicy.YouTubeId(target) != null && sharer.BuildsMusic())
                {
                    try
                    {
                        opus = (await ytDlp.DownloadOpusAsync(target, cacheDir, config.MaxDurationSeconds, ct)).File;
                        Plugin.Log.Information($"Using YouTube's Opus audio for the shared copy of \"{title}\"");
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Plugin.Log.Information($"No Opus audio for \"{title}\", sharing the AAC version ({RetryPolicy.Short(ex.Message)})");
                    }
                }

                try
                {
                    gainDb = await gainTask;
                    scd = await Task.Run(() => sharer.BuildScd(file, ct, opus, gainDb), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Plugin.Log.Warning(ex, "Could not prepare song for sharing");
                    notify($"Couldn't prepare \"{title}\" for sharing, playing it just for you. ({ex.Message})");
                }
                finally
                {
                    if (opus != null) DeleteFile(opus); // only needed for the conversion
                }
            }

            // The in-game copy already has the adjustment built in; your own player applies it while playing.
            gainDb = await gainTask;
            return new Track(file, title, req, scd) { GainDb = gainDb };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (cts.IsCancellationRequested) throw;
            return null; // removed from the queue while downloading
        }
        catch (Exception ex)
        {
            Plugin.Log.Warning(ex, $"Download failed for {req.Url}");
            var (reason, canRetry) = RetryPolicy.Explain(ex);
            onFailed(req, reason, canRetry);
            notify($"Couldn't play {req.Sender}'s song: {reason}.");
            return null;
        }
    }

    private bool updatedYtDlp;

    /// <summary>
    /// Downloads with automatic retries for temporary failures (network, YouTube throttling or bot checks):
    /// waits a few seconds between tries, and updates yt-dlp once before the last try. Failures a retry can't
    /// fix (private, removed, age-restricted, too long, live...) aren't retried.
    /// </summary>
    private async Task<(string File, string Title)> DownloadWithRetriesAsync(SongRequest req, string target, CancellationToken ct)
    {
        // Saved from an earlier request? Then it starts right away.
        var videoId = RetryPolicy.YouTubeId(target);
        if (config.CacheSongs && videoId != null && library.TryGet(videoId) is { } saved)
        {
            Plugin.Log.Information($"Using saved copy of {videoId}: {saved.Title}");
            return saved;
        }

        var retries = config.AutoRetry ? Math.Clamp(config.RetryAttempts, 0, 5) : 0;
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var keep = config.CacheSongs && videoId != null;
                var song = await ytDlp.DownloadAudioAsync(target, keep ? library.Folder : cacheDir, config.MaxDurationSeconds, ct,
                    keep ? videoId : null);
                var title = song.DisplayTitle;
                req.Seconds ??= song.Seconds;
                if (keep) library.Save(videoId!, title, song.File);
                return (song.File, title);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && attempt < retries && RetryPolicy.IsRetryable(ex))
            {
                var reason = RetryPolicy.Short(ex.Message);
                Plugin.Log.Warning($"Download failed for {target} (try {attempt + 1}/{retries + 1}): {reason}");
                notify($"Download failed for {req.Sender}'s song ({reason}). Retrying ({attempt + 1}/{retries})...");

                if (attempt == retries - 1 && !updatedYtDlp)
                {
                    updatedYtDlp = true; // once per session: YouTube changes often break older yt-dlp versions
                    try { await ytDlp.UpdateAsync(ct); } catch (Exception uex) when (uex is not OperationCanceledException) { Plugin.Log.Debug(uex, "yt-dlp update failed"); }
                }
                await Task.Delay(TimeSpan.FromSeconds(4 * (attempt + 1)), ct);
            }
        }
    }

    private async Task PlayAsync(Track track, CancellationToken ct)
    {
        skipRequested = false;

        if (track.ScdPath != null)
        {
            try
            {
                WaitingForSync = true;
                Syncing = track;
                notify($"Sharing \"{track.Title}\" through Lightless, starting in a few seconds...");
                await sharer.PrepareAsync(track.ScdPath, () => skipRequested, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Plugin.Log.Warning(ex, "Sharing failed");
                notify($"Couldn't share through Lightless, playing it just for you. ({ex.Message})");
                track = track with { ScdPath = null };
            }
            finally
            {
                WaitingForSync = false;
                Syncing = null;
            }

            if (skipRequested)
            {
                await sharer.ClearAsync(redrawCharacter: true);
                return;
            }
        }

        TaskCompletionSource done;
        try
        {
            lock (playLock)
            {
                reader = new MediaFoundationReader(track.File);
                // Volume is applied to Tundy's own samples. WaveOutEvent.Volume would change the volume of the
                // whole game process in Windows, which is what used to mute all in-game audio.
                volume = new VolumeSampleProvider(reader.ToSampleProvider()) { Volume = VolumeFor(track) };
                output = OpenOutput(volume);
                done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                output.PlaybackStopped += (_, _) => done.TrySetResult();
                Current = track;
                output.Play();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Tundy's own player couldn't start. The song is already on your dance (when shared): take it off again,
            // or every time you did the emote it would play, for you and your pairs, until the next song.
            Plugin.Log.Warning(ex, $"Couldn't start \"{track.Title}\"");
            notify($"Couldn't play \"{track.Title}\": {ex.Message}");
            lock (playLock)
            {
                output?.Dispose();
                reader?.Dispose();
                output = null;
                reader = null;
                volume = null;
                Current = null;
            }
            if (track.ScdPath != null) await sharer.ClearAsync(redrawCharacter: true);
            return;
        }

        lock (queueLock)
        {
            history.Add(new HistoryEntry(track.Title, track.Request, DateTime.Now));
            if (history.Count > MaxHistory) history.RemoveAt(0);
        }

        // With announcements on, your character already posts the song in chat: no second line for you.
        if (config.AnnounceSongs) Plugin.Log.Information($"Now playing: {track.Title} (from {track.Request.Sender})");
        else notify($"Now playing: {track.Title} (from {track.Request.Sender})");
        TrackStarted?.Invoke(track);

        if (track.ScdPath != null && config.ShareAutoEmote)
        {
            var scd = track.ScdPath;
            _ = Task.Run(async () =>
            {
                try
                {
                    await sharer.StartForEveryoneAsync(scd, ct);
                    if (!sharer.LastCheckOk) notify(sharer.LastCheck);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    Plugin.Log.Warning(ex, "Could not perform share emote");
                }
            });
        }

        try
        {
            using (ct.Register(() => done.TrySetResult()))
                await done.Task;
        }
        finally
        {
            // Take the song off your character, always, and redraw: the redraw is what makes Lightless send your
            // pairs the silence. Without it their games keep the song on your dance and play it every time you do
            // the emote. If you're still dancing, the redraw restarts the dance with the silence (no bow).
            if (track.ScdPath != null)
            {
                try { await sharer.ClearAsync(redrawCharacter: true); }
                catch (Exception ex) { Plugin.Log.Warning(ex, "Couldn't take the song off your character"); }
            }

            lock (playLock)
            {
                output?.Dispose();
                reader?.Dispose();
                output = null;
                reader = null;
                volume = null;
                Current = null;
            }
        }
    }

    // Set once a sound device refused 32-bit float audio: later songs go straight to 16-bit.
    private static bool use16Bit;

    /// <summary>
    /// Opens Windows' audio output for Tundy's player. Most sound devices take 32-bit float samples; some (certain
    /// drivers, Bluetooth headsets in call mode, some USB or surround setups) refuse them, so it falls back to 16-bit
    /// (CD quality, more than the downloaded songs hold; Windows' mixer converts everything anyway).
    /// </summary>
    private static WaveOutEvent OpenOutput(ISampleProvider samples)
    {
        if (!use16Bit)
        {
            var output = new WaveOutEvent();
            try
            {
                output.Init(samples);
                return output;
            }
            catch (NAudio.MmException ex)
            {
                output.Dispose();
                use16Bit = true;
                Plugin.Log.Information($"The sound device refused 32-bit float audio ({ex.Result}); playing as 16-bit from now on");
            }
        }

        var fallback = new WaveOutEvent();
        try
        {
            fallback.Init(samples, convertTo16Bit: true);
            return fallback;
        }
        catch
        {
            fallback.Dispose();
            throw;
        }
    }

    private static void DeleteFile(string file)
    {
        try { File.Delete(file); } catch { /* ignored */ }
    }

    public void Dispose()
    {
        cts.Cancel();
        lock (playLock)
        {
            output?.Stop();
            output?.Dispose();
            reader?.Dispose();
        }
        try { Directory.Delete(cacheDir, true); } catch { /* ignored */ }
    }
}
