/*
 * Copyright (c) 2010-2026 GraphDefined GmbH <achim.friedland@graphdefined.com>
 * This file is part of Vanaheimr Mimir <https://www.github.com/Vanaheimr/Mimir>
 *
 * Licensed under the Affero GPL license, Version 3.0 (the "License");
 * you may not use this file except in compliance with the License.
 * You may obtain a copy of the License at
 *
 *     http://www.gnu.org/licenses/agpl.html
 *
 * Unless required by applicable law or agreed to in writing, software
 * distributed under the License is distributed on an "AS IS" BASIS,
 * WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
 * See the License for the specific language governing permissions and
 * limitations under the License.
 */

#region Usings

using System.Net;
using System.Threading.Channels;
using System.Globalization;
using System.Security.Cryptography;

#endregion

namespace org.GraphDefined.Vanaheimr.Mimir.SyncClient
{

    /// <summary>
    /// How much a message of the sync matters.
    /// </summary>
    public enum SyncLogLevel
    {
        Debug,
        Info,
        Warning,
        Error
    }


    /// <summary>
    /// What one pass of the sync did.
    /// </summary>
    /// <param name="Server">The server it talked to last.</param>
    /// <param name="Downloaded">Files that came down.</param>
    /// <param name="Uploaded">Files that went up.</param>
    /// <param name="RemovedHere">Files and directories removed here, because they were removed there.</param>
    /// <param name="RemovedThere">Files and directories removed there, because they were removed here.</param>
    /// <param name="Moved">Files moved there, because they were moved here.</param>
    /// <param name="Conflicts">Files changed on both sides: the one here became a conflict copy.</param>
    /// <param name="Problems">What could not be done, and is tried again.</param>
    public sealed record SyncReport(SyncServer?  Server,
                                    Int32        Downloaded,
                                    Int32        Uploaded,
                                    Int32        RemovedHere,
                                    Int32        RemovedThere,
                                    Int32        Moved,
                                    Int32        Conflicts,
                                    Int32        Problems)
    {

        /// <summary>
        /// Whether anything changed, on either side.
        /// </summary>
        public Boolean Changed
            => Downloaded + Uploaded + RemovedHere + RemovedThere + Moved + Conflicts > 0;

    }


    /// <summary>
    /// A folder on this computer, kept alike with a folder on the servers:
    /// what changes there comes here, what changes here goes there - to
    /// whichever server is up.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The servers' feed gives the state of every file with its version.
    /// The client keeps the base - what both sides last agreed on - in
    /// .mimir-sync/ inside the folder, a name the servers never take, and
    /// tells by it which side changed. A file changed on both sides keeps the
    /// servers' version; the one here becomes a conflict copy beside it,
    /// which goes up as well. A change wins over a removal.
    /// </para>
    /// <para>
    /// The feed's cursor is kept for every server. A server the client never
    /// talked to gives the state of everything once - files that are alike
    /// are recognised by their SHA-256, and nothing is loaded again. A change
    /// a server took and was gone with before it handed it on is sent once
    /// more to the next one.
    /// </para>
    /// </remarks>
    public sealed class SyncFolder : IAsyncDisposable
    {

        #region (private class) Pass

        private sealed class Pass
        {
            public Int32 Downloaded, Uploaded, RemovedHere, RemovedThere, Moved, Conflicts, Problems, Steps;
        }

        #endregion

        #region (private record) LocalState

        private sealed record LocalState(Boolean IsDirectory,
                                         Int64   Size,
                                         Int64   Ticks)
        {
            public static LocalState? Of(String Path)
            {

                var file = new FileInfo(Path);

                if (file.Exists)
                    return new LocalState(false, file.Length, file.LastWriteTimeUtc.Ticks);

                return Directory.Exists(Path)
                           ? new LocalState(true, 0, 0)
                           : null;

            }
        }

        #endregion

        #region Data

        /// <summary>
        /// The directory inside the folder where the client keeps its own.
        /// </summary>
        public const String StateDirectoryName = ".mimir-sync";

        private static readonly Boolean          caseInsensitive  = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS();
        private static readonly StringComparison nameComparison   = caseInsensitive ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

        private readonly SemaphoreSlim           gate             = new (1, 1);
        private readonly Channel<Boolean>        localChanges     = Channel.CreateBounded<Boolean>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        private readonly HashSet<String>         warned           = new (StringComparer.Ordinal);
        private readonly Dictionary<String, (Int64 Size, Int64 Ticks)> refused = new (StringComparer.Ordinal);
        private          SyncDatabase?           database;
        private          Boolean                 verifyPending    = true;
        private          Boolean                 remoteThere;
        private          DateTimeOffset          learnedServers   = DateTimeOffset.MinValue;
        private          FileSystemWatcher?      watcher;

        #endregion

        #region Properties

        /// <summary>
        /// The API of the servers.
        /// </summary>
        public MimirApi   Api                  { get; }

        /// <summary>
        /// The folder on this computer.
        /// </summary>
        public String     LocalDirectory       { get; }

        /// <summary>
        /// The path on the servers it is kept alike with, as the login sees
        /// it: "/home", "/team/photos".
        /// </summary>
        public String     RemotePath           { get; }

        /// <summary>
        /// Where the client keeps its own: .mimir-sync inside the folder.
        /// </summary>
        public String     StateDirectory
            => Path.Combine(LocalDirectory, StateDirectoryName);

        /// <summary>
        /// How long the servers are asked to wait for a change, in one request.
        /// </summary>
        public TimeSpan   FeedWait             { get; init; } = TimeSpan.FromSeconds(30);

        /// <summary>
        /// How often the folder is looked through, besides when it says it changed.
        /// </summary>
        public TimeSpan   ScanInterval         { get; init; } = TimeSpan.FromMinutes(5);

        /// <summary>
        /// How long it waits for more after a change here, before it syncs.
        /// </summary>
        public TimeSpan   Debounce             { get; init; } = TimeSpan.FromSeconds(1);

        /// <summary>
        /// How long it waits after a pass that could reach no server.
        /// </summary>
        public TimeSpan   RetryDelay           { get; init; } = TimeSpan.FromSeconds(10);

        /// <summary>
        /// Names never synced, besides .mimir-sync and Mimir's own.
        /// </summary>
        public Func<String, Boolean> Ignore    { get; init; } = DefaultIgnore;

        /// <summary>
        /// When the last pass ended that reached its end; null before the first.
        /// </summary>
        public DateTimeOffset?  LastPass       { get; private set; }

        /// <summary>
        /// What that pass did.
        /// </summary>
        public SyncReport?      LastReport     { get; private set; }

        /// <summary>
        /// Why the last pass did not reach its end; null where it did.
        /// </summary>
        public String?          LastError      { get; private set; }

        #endregion

        #region Events

        /// <summary>
        /// What the sync does and what goes wrong.
        /// </summary>
        public event Action<SyncLogLevel, String>? Logged;

        /// <summary>
        /// A pass ended, well or not: <see cref="LastPass"/>, <see cref="LastReport"/>
        /// and <see cref="LastError"/> say how.
        /// </summary>
        public event Action<SyncFolder>? Passed;

        #endregion

        #region Constructor(s)

        /// <summary>
        /// The folder on this computer, to be kept alike with the path on the servers.
        /// </summary>
        public SyncFolder(MimirApi  Api,
                          String    LocalDirectory,
                          String    RemotePath)
        {

            this.Api             = Api;
            this.LocalDirectory  = Path.GetFullPath(LocalDirectory);
            this.RemotePath      = NormalizeRemote(RemotePath);

            Api.Servers.Switched += OnSwitched;

        }

        private void OnSwitched(SyncServer? Before, SyncServer Now)
        {

            if (Before is not null)
            {
                Log(SyncLogLevel.Warning, $"Now with {Now}; {Before} does not answer.");
                verifyPending = true;
            }

        }

        private static String NormalizeRemote(String Path)
        {

            var segments = Path.Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (segments.Any(segment => segment is "." or ".."))
                throw new ArgumentException($"'{Path}' is no path on the servers.", nameof(Path));

            return "/" + String.Join("/", segments);

        }

        #endregion


        #region (static) DefaultIgnore(Name)

        /// <summary>
        /// What is never synced by default: what operating systems and office
        /// programs leave beside the files.
        /// </summary>
        public static Boolean DefaultIgnore(String Name)

            => Name is ".DS_Store" or "Thumbs.db" or "desktop.ini" or ".directory" ||
               Name.StartsWith("~$",        StringComparison.Ordinal) ||
               Name.StartsWith(".~lock.",   StringComparison.Ordinal) ||
               Name.EndsWith  (".tmp",      StringComparison.OrdinalIgnoreCase) ||
               Name.EndsWith  (".partial",  StringComparison.OrdinalIgnoreCase);

        #endregion

        #region SyncAsync(CancellationToken)

        /// <summary>
        /// One pass: what changed there comes here, then what changed here
        /// goes there.
        /// </summary>
        public async Task<SyncReport> SyncAsync(CancellationToken CancellationToken = default)
        {

            try
            {

                var report  = await PassAsync(CancellationToken).ConfigureAwait(false);

                LastPass    = DateTimeOffset.UtcNow;
                LastReport  = report;
                LastError   = null;

                RaisePassed();

                return report;

            }
            catch (Exception e) when (e is not OperationCanceledException || !CancellationToken.IsCancellationRequested)
            {

                LastError = e.Message;

                RaisePassed();

                throw;

            }

        }

        private void RaisePassed()
        {
            try
            {
                Passed?.Invoke(this);
            }
            catch
            {
                // A listener that fails does not stop the sync.
            }
        }

        private async Task<SyncReport> PassAsync(CancellationToken CancellationToken)
        {

            await gate.WaitAsync(CancellationToken).ConfigureAwait(false);

            try
            {

                // A folder that is not there - a disk not plugged in - is not
                // taken for everything removed.
                if (!Directory.Exists(LocalDirectory))
                    throw new DirectoryNotFoundException($"'{LocalDirectory}' is not there: nothing is synced, and nothing removed.");

                Directory.CreateDirectory(Incoming);

                database ??= SyncDatabase.Load(StateFile, RemotePath);

                var pass = new Pass();

                try
                {

                    await LearnServersAsync(CancellationToken).ConfigureAwait(false);
                    await PullAsync(pass, CancellationToken).ConfigureAwait(false);

                    if (verifyPending)
                    {
                        verifyPending = false;
                        await VerifyPendingAsync(pass, CancellationToken).ConfigureAwait(false);
                    }

                    // The path there, made where it is not: what goes there
                    // needs a directory to go into.
                    if (!remoteThere)
                    {

                        try
                        {
                            if (await Api.EnsureFolderAsync(RemotePath, CancellationToken).ConfigureAwait(false))
                                Log(SyncLogLevel.Info, $"{RemotePath} was not there on {Api.Servers.Current}: it was made.");
                        }
                        catch (MimirApiException e)
                        {
                            throw new MimirApiException(e.Status, e.Error, $"{RemotePath} is not there on {Api.Servers.Current}, and cannot be made: {e.Message}");
                        }

                        remoteThere = true;

                    }

                    await PushAsync(pass, CancellationToken).ConfigureAwait(false);

                }
                catch (ServerFailedException)
                {
                    verifyPending = true;
                    throw;
                }
                finally
                {
                    database.Save(StateFile);
                }

                var report = new SyncReport(Api.Servers.Current, pass.Downloaded, pass.Uploaded, pass.RemovedHere, pass.RemovedThere, pass.Moved, pass.Conflicts, pass.Problems);

                if (report.Changed)
                    Log(SyncLogLevel.Info, $"Synced with {report.Server}: {report.Downloaded} down, {report.Uploaded} up, {report.Moved} moved, " +
                                           $"{report.RemovedHere} removed here, {report.RemovedThere} there, {report.Conflicts} conflicts.");

                return report;

            }
            finally
            {
                gate.Release();
            }

        }

        #endregion

        #region RunAsync(CancellationToken)

        /// <summary>
        /// Sync, and sync again whenever something changes here or there -
        /// until it is cancelled. A server that is down is passed over; where
        /// all are, it waits and tries again.
        /// </summary>
        public async Task RunAsync(CancellationToken CancellationToken)
        {

            StartWatching();

            var lastScan = DateTimeOffset.MinValue;

            while (!CancellationToken.IsCancellationRequested)
            {

                try
                {

                    await SyncAsync(CancellationToken).ConfigureAwait(false);
                    lastScan = DateTimeOffset.UtcNow;

                    // Here, after a pass: a folder that was not there at first -
                    // a disk plugged in later - is watched once it is.
                    StartWatching();

                }
                catch (OperationCanceledException) when (CancellationToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception e) when (e is ServersUnavailableException or ServerFailedException or DirectoryNotFoundException or HttpRequestException)
                {
                    Log(SyncLogLevel.Warning, e.Message);
                    await Task.Delay(RetryDelay, CancellationToken).ConfigureAwait(false);
                    continue;
                }

                // A wrong password, a folder that cannot be read: told, and
                // tried again after a while - the cause may go away.
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    Log(SyncLogLevel.Error, e.Message);
                    await Task.Delay(RetryDelay * 6, CancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Until something changed: here, there, or the time for a look
                // through everything has come.
                while (!CancellationToken.IsCancellationRequested)
                {

                    using var wait   = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken);
                    var       local  = localChanges.Reader.WaitToReadAsync(wait.Token).AsTask();
                    var       remote = RemoteChangedAsync(wait.Token);
                    var       due    = Task.Delay(ScanInterval - (DateTimeOffset.UtcNow - lastScan) is { Ticks: > 0 } left ? left : TimeSpan.Zero, wait.Token);

                    var first = await Task.WhenAny(local, remote, due).ConfigureAwait(false);

                    wait.Cancel();

                    try { await Task.WhenAll(local, remote, due).ConfigureAwait(false); } catch { }

                    if (CancellationToken.IsCancellationRequested)
                        break;

                    if (first == local)
                    {
                        // More may come: a program writes a file in many steps.
                        await Task.Delay(Debounce, CancellationToken).ConfigureAwait(false);
                        while (localChanges.Reader.TryRead(out _)) { }
                        break;
                    }

                    if (first == due || (first == remote && remote.IsCompletedSuccessfully && remote.Result))
                        break;

                }

            }

        }

        /// <summary>
        /// Whether the feed has something new - waiting for it as long as the
        /// servers wait. Asks without moving the cursor on: the pass reads it.
        /// </summary>
        private async Task<Boolean> RemoteChangedAsync(CancellationToken CancellationToken)
        {

            try
            {

                var page = await Api.GetFeedAsync(CursorOf, Below, FeedWait, Max: 1, CancellationToken).ConfigureAwait(false);

                return page.Reset || page.More || page.States.Count > 0;

            }
            catch (OperationCanceledException)
            {
                return false;
            }
            catch (Exception e) when (e is ServersUnavailableException or ServerFailedException or MimirApiException or HttpRequestException)
            {
                // No server: the next pass finds out again, after a while.
                await Task.Delay(RetryDelay, CancellationToken).ConfigureAwait(false);
                return true;
            }

        }

        private void StartWatching()
        {

            if (watcher is not null || !Directory.Exists(LocalDirectory))
                return;

            watcher = new FileSystemWatcher(LocalDirectory) {
                          IncludeSubdirectories  = true,
                          NotifyFilter           = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                          InternalBufferSize     = 64 * 1024
                      };

            FileSystemEventHandler changed = (_, e) => {
                                                 if (!IsOwn(e.FullPath))
                                                     localChanges.Writer.TryWrite(true);
                                             };

            watcher.Changed += changed;
            watcher.Created += changed;
            watcher.Deleted += changed;
            watcher.Renamed += (sender, e) => changed(sender, e);
            watcher.Error   += (_, _) => localChanges.Writer.TryWrite(true);

            watcher.EnableRaisingEvents = true;

        }

        private Boolean IsOwn(String FullPath)

            => FullPath.StartsWith(StateDirectory, nameComparison);

        #endregion


        #region (private) LearnServersAsync(...)

        /// <summary>
        /// The other servers, as a server names them - now and then.
        /// </summary>
        private async Task LearnServersAsync(CancellationToken CancellationToken)
        {

            if (DateTimeOffset.UtcNow - learnedServers < TimeSpan.FromHours(1))
                return;

            try
            {

                var servers = await Api.GetServersAsync(CancellationToken).ConfigureAwait(false);

                if (Api.Servers.Learn(servers))
                    Log(SyncLogLevel.Info, "Servers known now: " + String.Join(", ", Api.Servers.Servers));

                learnedServers = DateTimeOffset.UtcNow;

            }
            catch (MimirApiException e)
            {
                Log(SyncLogLevel.Debug, $"The servers could not be asked for the others: {e.Message}");
                learnedServers = DateTimeOffset.UtcNow;
            }

        }

        #endregion

        #region (private) PullAsync(...)

        /// <summary>
        /// What changed there, brought here: page by page of the feed, the
        /// cursor kept after each.
        /// </summary>
        private async Task PullAsync(Pass               Pass,
                                     CancellationToken  CancellationToken)
        {

            var db = database!;

            // What could not be applied when it came: asked for once more.
            foreach (var rel in db.Deferred.ToArray())
            {

                db.Deferred.Remove(rel);

                var (_, state) = await Api.GetStateAsync(Remote(rel), CancellationToken).ConfigureAwait(false);

                if (state is not null)
                    await ApplyAsync(state, Pass, CancellationToken).ConfigureAwait(false);

            }

            while (true)
            {

                var page = await Api.GetFeedAsync(CursorOf, Below, Max: 1000, CancellationToken: CancellationToken).ConfigureAwait(false);

                if (page.Reset)
                    Log(SyncLogLevel.Debug, $"{page.Server} gives the state of everything.");

                db.Places.Clear();
                db.Places.AddRange(page.Places);

                EnsurePlaces();

                foreach (var state in page.States)
                    await ApplyAsync(state, Pass, CancellationToken).ConfigureAwait(false);

                db.Cursors[page.Server.Url.ToString()] = page.Cursor;

                if (Pass.Steps > 1000)
                {
                    db.Save(StateFile);
                    Pass.Steps = 0;
                }

                if (!page.More)
                    break;

            }

        }

        private String? CursorOf(SyncServer Server)
            => database?.Cursors.GetValueOrDefault(Server.Url.ToString());

        private String? Below
            => RemotePath == "/" ? null : RemotePath;

        /// <summary>
        /// The places of the login below the synced path - its private
        /// directory, the mounts - as directories here.
        /// </summary>
        private void EnsurePlaces()
        {
            foreach (var place in database!.Places)
                if (Rel(place.Path) is String rel && rel.Length > 0)
                    Directory.CreateDirectory(LocalPath(rel));
        }

        #endregion

        #region (private) ApplyAsync(State, Pass, CancellationToken)

        /// <summary>
        /// One state from the servers, applied here - where it is new to this
        /// client. A change that could not be applied now is asked for again
        /// in the next pass.
        /// </summary>
        private async Task ApplyAsync(RemoteState        State,
                                      Pass               Pass,
                                      CancellationToken  CancellationToken)
        {

            if (Rel(State.Path) is not String rel || rel.Length == 0 || IsFixed(rel))
                return;

            if (rel.Split('/').Any(name => name == StateDirectoryName || Ignore(name)))
                return;

            if (!IsValidLocalPath(rel, out var why))
            {
                WarnOnce("name:" + rel, $"'{State.Path}' is not synced: {why}");
                return;
            }

            try
            {
                await ApplyStateAsync(rel, State, Pass, CancellationToken).ConfigureAwait(false);
                Pass.Steps++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or MimirApiException)
            {
                Pass.Problems++;
                database!.Deferred.Add(rel);
                Log(SyncLogLevel.Warning, $"'{State.Path}' could not be brought here, and is tried again: {e.Message}");
            }

        }

        private async Task ApplyStateAsync(String             Rel,
                                           RemoteState        State,
                                           Pass               Pass,
                                           CancellationToken  CancellationToken)
        {

            var db    = database!;
            var known = db.Entries.GetValueOrDefault(Rel);

            #region A change of ours, and something after it: ours is there, the rest is applied as a change there

            // The feed shows only the last state of a path: an upload of ours
            // and what came after it - somebody removed it, changed it - may
            // come as one. The version the server gave the upload tells it from
            // a server that lacks the upload, which is sent it again.
            if (known is { Pending: true, Sent: SyncVersion sent } && State.Version.Compare(sent) == SyncOrder.After)
            {
                known.Version  = sent;
                known.Pending  = false;
                known.Repush   = false;
                known.Sent     = null;
            }

            #endregion

            #region Not new: a version this client knows already - or an older one

            if (known?.Version is SyncVersion version)
            {

                var order = State.Version.Compare(version);

                if (order is SyncOrder.Equal or SyncOrder.Before)
                {

                    // The server lacks a change of ours: it went to another
                    // one that was gone before it handed it on. Again, then.
                    if (known.Pending)
                    {
                        if (!known.Repush)
                            Log(SyncLogLevel.Info, $"{Api.Servers.Current} lacks '{State.Path}' as it was changed here: it is sent again.");
                        known.Repush  = true;
                        known.ETag    = State.Deleted || State.IsDirectory ? null : State.ETag;
                        return;
                    }

                    // The same content at another time.
                    if (order == SyncOrder.Equal && !State.Deleted && !State.IsDirectory && State.ETag != known.ETag && State.Modified is DateTimeOffset modified)
                    {

                        var local = LocalState.Of(LocalPath(Rel));

                        known.ETag         = State.ETag;
                        known.ServerTicks  = modified.UtcTicks;

                        if (local is { IsDirectory: false } && !Changed(local, known))
                        {
                            File.SetLastWriteTimeUtc(LocalPath(Rel), modified.UtcDateTime);
                            known.LocalTicks = File.GetLastWriteTimeUtc(LocalPath(Rel)).Ticks;
                        }

                    }

                    return;

                }

            }

            #endregion

            #region A change of ours, shown back

            if (known is { Pending: true } && known.Deleted == State.Deleted && known.IsDirectory == State.IsDirectory &&
                (State.Deleted || State.IsDirectory || State.Sha256 == known.Sha256))
            {

                if (State.Deleted)
                {
                    db.Entries.Remove(Rel);
                    return;
                }

                known.Version  = State.Version;
                known.Pending  = false;
                known.Repush   = false;
                known.Sent     = null;

                if (!State.IsDirectory)
                {
                    known.ETag         = State.ETag;
                    known.ServerTicks  = State.Modified?.UtcTicks ?? known.ServerTicks;
                }

                return;

            }

            #endregion

            var path    = LocalPath(Rel);
            var here    = LocalState.Of(path);

            #region Removed there

            if (State.Deleted)
            {

                if (here is null)
                {
                    db.Entries.Remove(Rel);
                    return;
                }

                if (here.IsDirectory)
                {

                    if (RemoveDirectoryIfEmpty(path))
                    {
                        Pass.RemovedHere++;
                        db.Entries.Remove(Rel);
                    }
                    else
                    {
                        // Something new in it here: it stays, and goes up.
                        db.Entries.Remove(Rel);
                    }

                    return;

                }

                // A change here wins over the removal there: it goes up again.
                if (known is null || known.IsDirectory || known.Deleted || known.Pending || Changed(here, known))
                {
                    db.Entries.Remove(Rel);
                    return;
                }

                File.Delete(path);
                db.Entries.Remove(Rel);
                Pass.RemovedHere++;

                return;

            }

            #endregion

            #region A directory

            if (State.IsDirectory)
            {

                if (here is { IsDirectory: false })
                {
                    if (known is { IsDirectory: false, Deleted: false } && !Changed(here, known))
                        File.Delete(path);
                    else
                    {
                        MoveAside(path, here);
                        Pass.Conflicts++;
                    }
                }

                Directory.CreateDirectory(path);

                db.Entries[Rel] = new BaseEntry {
                                      IsDirectory  = true,
                                      Version      = State.Version
                                  };

                return;

            }

            #endregion

            #region A file

            if (here is { IsDirectory: true })
            {

                if (!RemoveDirectoryIfEmpty(path))
                {
                    WarnOnce("kind:" + Rel, $"'{State.Path}' is a file there and a directory with something in it here: it is not synced until one of them goes.");
                    return;
                }

                here = null;

            }

            if (here is not null)
            {

                if (known is null && caseInsensitive && ActualName(path) is String actual && actual != Path.GetFileName(path))
                {
                    WarnOnce("case:" + Rel, $"'{State.Path}' is not synced: '{actual}' is here already, and this computer does not tell the two apart.");
                    return;
                }

                // The same content: nothing to load.
                if (here.Size == State.Size && State.Sha256 is String sha256 &&
                    ((known is { IsDirectory: false, Deleted: false } && !Changed(here, known) && known.Sha256 == sha256) ||
                     await HashAsync(path, CancellationToken).ConfigureAwait(false) == sha256))
                {

                    db.Entries[Rel] = new BaseEntry {
                                          Size         = State.Size,
                                          LocalTicks   = here.Ticks,
                                          ServerTicks  = State.Modified?.UtcTicks ?? 0,
                                          Sha256       = sha256,
                                          ETag         = State.ETag,
                                          Version      = State.Version
                                      };

                    return;

                }

                // Changed on both sides: the one here goes aside.
                if (known is null || known.IsDirectory || known.Deleted || Changed(here, known))
                {
                    MoveAside(path, here);
                    Pass.Conflicts++;
                    here = null;
                }

            }

            if (await DownloadAsync(Rel, State, here, CancellationToken).ConfigureAwait(false))
                Pass.Downloaded++;

            #endregion

        }

        #endregion

        #region (private) DownloadAsync(Rel, State, Expected, CancellationToken)

        /// <summary>
        /// The file, loaded into a file of its own first, checked, given the
        /// time of its change there, and put in place - only where the one
        /// here is still as it was.
        /// </summary>
        private async Task<Boolean> DownloadAsync(String             Rel,
                                                  RemoteState        State,
                                                  LocalState?        Expected,
                                                  CancellationToken  CancellationToken)
        {

            var path      = LocalPath(Rel);
            var temporary = Path.Combine(Incoming, Guid.NewGuid().ToString("N"));

            try
            {

                var downloaded = await Api.DownloadAsync(Remote(Rel), temporary, CancellationToken).ConfigureAwait(false);

                // Changed there meanwhile: its next state comes.
                if ((State.Sha256 is String sha256 && downloaded.Sha256 != sha256) || downloaded.Length != State.Size)
                {
                    database!.Deferred.Add(Rel);
                    return false;
                }

                if (State.Modified is DateTimeOffset modified)
                    File.SetLastWriteTimeUtc(temporary, modified.UtcDateTime);

                // Changed here meanwhile: the next pass sees it.
                if (LocalState.Of(path) != Expected)
                {
                    database!.Deferred.Add(Rel);
                    return false;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.Move(temporary, path, overwrite: true);

                database!.Entries[Rel] = new BaseEntry {
                                             Size         = downloaded.Length,
                                             LocalTicks   = File.GetLastWriteTimeUtc(path).Ticks,
                                             ServerTicks  = State.Modified?.UtcTicks ?? 0,
                                             Sha256       = downloaded.Sha256,
                                             ETag         = State.ETag ?? downloaded.ETag,
                                             Version      = State.Version
                                         };

                return true;

            }
            catch (MimirApiException e) when (e.Status == HttpStatusCode.NotFound)
            {
                // Gone there meanwhile: its tombstone comes.
                return false;
            }
            finally
            {
                if (File.Exists(temporary))
                    File.Delete(temporary);
            }

        }

        #endregion

        #region (private) VerifyPendingAsync(...)

        /// <summary>
        /// The changes of ours no server showed back yet, asked for at the
        /// server talked to now: a change it lacks is sent again.
        /// </summary>
        private async Task VerifyPendingAsync(Pass               Pass,
                                              CancellationToken  CancellationToken)
        {

            foreach (var (rel, entry) in database!.Entries.Where(pair => pair.Value.Pending).ToArray())
            {

                var (_, state) = await Api.GetStateAsync(Remote(rel), CancellationToken).ConfigureAwait(false);

                if (state is not null)
                {
                    await ApplyAsync(state, Pass, CancellationToken).ConfigureAwait(false);
                    continue;
                }

                // Nothing known of it there.
                if (entry.Deleted)
                    database.Entries.Remove(rel);

                else
                {
                    entry.Repush  = true;
                    entry.ETag    = null;
                }

            }

        }

        #endregion

        #region (private) PushAsync(...)

        /// <summary>
        /// What changed here, taken there: new directories, then new and
        /// changed files - moves as moves - then what was removed.
        /// </summary>
        private async Task PushAsync(Pass               Pass,
                                     CancellationToken  CancellationToken)
        {

            var db           = database!;
            var directories  = new List<String>();
            var files        = new List<(String Rel, FileInfo File)>();

            Walk(new DirectoryInfo(LocalDirectory), "", directories, files);

            var seen         = new HashSet<String>(directories.Concat(files.Select(file => file.Rel)), StringComparer.Ordinal);

            #region New directories

            foreach (var rel in directories.OrderBy(Depth))
            {

                if (IsFixed(rel) || db.Entries.GetValueOrDefault(rel) is { IsDirectory: true, Deleted: false, Repush: false })
                    continue;

                if (!MayWrite(rel))
                {
                    WarnOnce("readonly:" + rel, $"'{Remote(rel)}' is new here, and may only be read there: it is not taken there.");
                    continue;
                }

                await Step(rel, Pass, async () => {

                    var known = db.Entries.GetValueOrDefault(rel);

                    // A file there before, a directory now.
                    if (known is { IsDirectory: false, Deleted: false })
                        await Api.DeleteAsync(Remote(rel), known.ETag, CancellationToken).ConfigureAwait(false);

                    await Api.CreateFolderAsync(Remote(rel), CancellationToken).ConfigureAwait(false);

                    db.Entries[rel] = new BaseEntry {
                                          IsDirectory  = true,
                                          Version      = known?.Version,
                                          Pending      = true
                                      };

                }).ConfigureAwait(false);

            }

            #endregion

            #region What is missing here: removed, or moved

            var missing = db.Entries.Where(pair => !pair.Value.Deleted && !seen.Contains(pair.Key) && !IsFixed(pair.Key)).
                                     Select(pair => pair.Key).
                                     ToList();

            var movable = missing.Where (rel => db.Entries[rel] is { IsDirectory: false, Sha256: not null }).
                                  ToLookup(rel => (db.Entries[rel].Sha256!, db.Entries[rel].Size)).
                                  ToDictionary(group => group.Key, group => new Queue<String>(group));

            #endregion

            #region New and changed files

            foreach (var (rel, file) in files)
            {

                var known  = db.Entries.GetValueOrDefault(rel);
                var ticks  = file.LastWriteTimeUtc.Ticks;

                if (known is { IsDirectory: false, Deleted: false, Repush: false } && file.Length == known.Size && ticks == known.LocalTicks)
                    continue;

                if (refused.TryGetValue(rel, out var was) && was == (file.Length, ticks))
                    continue;

                if (!MayWrite(rel))
                {
                    WarnOnce("readonly:" + rel, $"'{Remote(rel)}' changed here, and may only be read there: it is not taken there.");
                    continue;
                }

                await Step(rel, Pass, async () => {

                    var sha256 = await HashAsync(file.FullName, CancellationToken).ConfigureAwait(false);

                    // Touched only.
                    if (known is { IsDirectory: false, Deleted: false, Repush: false } && known.Sha256 == sha256)
                    {
                        known.Size        = file.Length;
                        known.LocalTicks  = ticks;
                        return;
                    }

                    #region Moved here: moved there

                    if (known is null or { Deleted: true } &&
                        movable.TryGetValue((sha256, file.Length), out var candidates) &&
                        candidates.TryDequeue(out var from))
                    {

                        var source = db.Entries[from];

                        try
                        {

                            var moved = await Api.MoveAsync(Remote(from), Remote(rel), source.ETag, CancellationToken).ConfigureAwait(false);

                            db.Entries[rel] = new BaseEntry {
                                                  Size         = file.Length,
                                                  LocalTicks   = ticks,
                                                  ServerTicks  = moved.Modified.UtcTicks,
                                                  Sha256       = sha256,
                                                  ETag         = moved.ETag,
                                                  Pending      = true,
                                                  Sent         = moved.Version
                                              };

                            db.Entries[from] = new BaseEntry {
                                                   Deleted  = true,
                                                   Version  = source.Version,
                                                   Pending  = true
                                               };

                            missing.Remove(from);
                            Pass.Moved++;

                            return;

                        }
                        catch (MimirApiException e)
                        {
                            Log(SyncLogLevel.Debug, $"'{Remote(from)}' could not be moved to '{Remote(rel)}' there ({e.Message}): it goes up instead.");
                        }

                    }

                    #endregion

                    var ifMatch    = known is { IsDirectory: false, Deleted: false } ? known.ETag : null;
                    var onlyIfNew  = ifMatch is null;

                    try
                    {

                        var (_, entry) = await Api.UploadAsync(Remote(rel),
                                                               file.FullName,
                                                               file.Length,
                                                               sha256,
                                                               new DateTimeOffset(ticks, TimeSpan.Zero),
                                                               ifMatch,
                                                               onlyIfNew,
                                                               CancellationToken).ConfigureAwait(false);

                        db.Entries[rel] = new BaseEntry {
                                              Size         = file.Length,
                                              LocalTicks   = ticks,
                                              ServerTicks  = entry.Modified.UtcTicks,
                                              Sha256       = sha256,
                                              ETag         = entry.ETag,
                                              Version      = known?.Version,
                                              Pending      = true,
                                              Sent         = entry.Version
                                          };

                        Pass.Uploaded++;

                    }

                    // Changed there meanwhile, or there already: as it is there now.
                    catch (MimirApiException e) when (e.Status == HttpStatusCode.PreconditionFailed)
                    {
                        await ResolveAsync(rel, Pass, CancellationToken).ConfigureAwait(false);
                    }

                    // Not for there: until it changes here.
                    catch (MimirApiException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.InsufficientStorage ||
                                                      e.Error is "InvalidPath")
                    {
                        refused[rel] = (file.Length, ticks);
                        throw;
                    }

                }).ConfigureAwait(false);

            }

            #endregion

            #region Removed here: removed there

            foreach (var rel in missing.OrderBy(rel => db.Entries[rel].IsDirectory).ThenByDescending(Depth))
            {

                var known = db.Entries[rel];

                if (!MayWrite(rel))
                {
                    // Only to be read there: it comes back.
                    db.Entries.Remove(rel);
                    db.Deferred.Add(rel);
                    continue;
                }

                await Step(rel, Pass, async () => {

                    try
                    {
                        await Api.DeleteAsync(Remote(rel), known.IsDirectory ? null : known.ETag, CancellationToken).ConfigureAwait(false);
                    }

                    // Changed there meanwhile: it comes back here.
                    catch (MimirApiException e) when (e.Status is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                    {
                        db.Entries.Remove(rel);
                        await ResolveAsync(rel, Pass, CancellationToken).ConfigureAwait(false);
                        return;
                    }

                    db.Entries[rel] = new BaseEntry {
                                          IsDirectory  = known.IsDirectory,
                                          Deleted      = true,
                                          Version      = known.Version,
                                          Pending      = true
                                      };

                    Pass.RemovedThere++;

                }).ConfigureAwait(false);

            }

            #endregion

            #region Removed here, and not yet there: again

            foreach (var (rel, known) in db.Entries.Where(pair => pair.Value is { Deleted: true, Repush: true }).ToArray())
            {

                await Step(rel, Pass, async () => {

                    try
                    {
                        await Api.DeleteAsync(Remote(rel), known.IsDirectory ? null : known.ETag, CancellationToken).ConfigureAwait(false);
                        known.Repush = false;
                    }
                    catch (MimirApiException e) when (e.Status is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict)
                    {
                        db.Entries.Remove(rel);
                        await ResolveAsync(rel, Pass, CancellationToken).ConfigureAwait(false);
                    }

                }).ConfigureAwait(false);

            }

            #endregion

        }

        /// <summary>
        /// One step of the push: what goes wrong with one file is told, and
        /// the others go on - unless no server is left.
        /// </summary>
        private async Task Step(String      Rel,
                                Pass        Pass,
                                Func<Task>  Do)
        {

            try
            {
                await Do().ConfigureAwait(false);
                Pass.Steps++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or MimirApiException)
            {
                Pass.Problems++;
                Log(SyncLogLevel.Warning, $"'{Remote(Rel)}' could not be taken there: {e.Message}");
            }

        }

        /// <summary>
        /// A file whose upload or removal found it changed there: its state
        /// now, applied here.
        /// </summary>
        private async Task ResolveAsync(String             Rel,
                                        Pass               Pass,
                                        CancellationToken  CancellationToken)
        {

            var (_, state) = await Api.GetStateAsync(Remote(Rel), CancellationToken).ConfigureAwait(false);

            if (state is null)
            {
                database!.Deferred.Add(Rel);
                return;
            }

            // Its version tells nothing new: the content does.
            if (database!.Entries.GetValueOrDefault(Rel) is BaseEntry known)
            {
                known.Version  = null;
                known.Pending  = false;
            }

            await ApplyAsync(state, Pass, CancellationToken).ConfigureAwait(false);

        }

        #endregion


        #region (private) Walk(...)

        /// <summary>
        /// Every directory and file here that is synced.
        /// </summary>
        private void Walk(DirectoryInfo                         Directory,
                          String                                Rel,
                          List<String>                          Directories,
                          List<(String Rel, FileInfo File)>     Files)
        {

            IEnumerable<FileSystemInfo> entries;

            try
            {
                entries = Directory.EnumerateFileSystemInfos();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                WarnOnce("read:" + Rel, $"'{Directory.FullName}' could not be read: {e.Message}");
                throw new IOException($"'{Directory.FullName}' could not be read, so nothing in it is taken for removed: {e.Message}", e);
            }

            foreach (var entry in entries)
            {

                var name = entry.Name;
                var rel  = Rel.Length == 0 ? name : Rel + "/" + name;

                if ((Rel.Length == 0 && name == StateDirectoryName) || name.StartsWith(".mimir-", StringComparison.Ordinal) || Ignore(name))
                    continue;

                if (entry.LinkTarget is not null)
                {
                    WarnOnce("link:" + rel, $"'{entry.FullName}' is a link, and links are not synced.");
                    continue;
                }

                if (entry is DirectoryInfo directory)
                {
                    Directories.Add(rel);
                    Walk(directory, rel, Directories, Files);
                }

                else if (entry is FileInfo file)
                    Files.Add((rel, file));

            }

        }

        #endregion

        #region (private) Paths

        private String StateFile
            => Path.Combine(StateDirectory, "state.json");

        private String Incoming
            => Path.Combine(StateDirectory, "incoming");

        /// <summary>
        /// The path relative to the folder, for a path on the servers - null
        /// for one that is not inside it.
        /// </summary>
        private String? Rel(String Remote)
        {

            if (RemotePath == "/")
                return Remote.TrimStart('/');

            if (Remote == RemotePath)
                return "";

            return Remote.StartsWith(RemotePath + "/", StringComparison.Ordinal)
                       ? Remote[(RemotePath.Length + 1)..]
                       : null;

        }

        /// <summary>
        /// The path on the servers.
        /// </summary>
        private String Remote(String Rel)

            => Rel.Length == 0
                   ? RemotePath
                   : RemotePath == "/"
                         ? "/" + Rel
                         : RemotePath + "/" + Rel;

        /// <summary>
        /// The path here.
        /// </summary>
        private String LocalPath(String Rel)

            => Rel.Length == 0
                   ? LocalDirectory
                   : Path.Combine(LocalDirectory, Rel.Replace('/', Path.DirectorySeparatorChar));

        private static Int32 Depth(String Rel)
            => Rel.Count(c => c == '/');

        /// <summary>
        /// Whether the path is a place of the login - its private directory, a
        /// mount - or lies above one: such a directory is the servers' own,
        /// never made or removed by a client.
        /// </summary>
        private Boolean IsFixed(String Rel)
        {

            var remote = Remote(Rel);

            return database!.Places.Any(place => place.Path == remote ||
                                                 place.Path.StartsWith(remote == "/" ? "/" : remote + "/", StringComparison.Ordinal));

        }

        /// <summary>
        /// Whether the login may change what is at the path there.
        /// </summary>
        private Boolean MayWrite(String Rel)
        {

            var remote = Remote(Rel);

            return database!.Places.Where  (place => remote.StartsWith(place.Path + "/", StringComparison.Ordinal)).
                                    OrderByDescending(place => place.Path.Length).
                                    FirstOrDefault()?.CanWrite == true;

        }

        #endregion

        #region (private) Local files

        /// <summary>
        /// Whether the file here changed since both sides last agreed.
        /// </summary>
        private static Boolean Changed(LocalState  Here,
                                       BaseEntry   Known)

            => Here.IsDirectory != Known.IsDirectory ||
               (!Here.IsDirectory && (Here.Size != Known.Size || Here.Ticks != Known.LocalTicks));

        private static async Task<String> HashAsync(String             Path,
                                                    CancellationToken  CancellationToken)
        {
            await using var stream = new FileStream(Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 81920, FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, CancellationToken).ConfigureAwait(false));
        }

        /// <summary>
        /// The file here, which lost to a change there, moved beside its place:
        /// "report.sync-conflict-20261214-080000-a1b2c3d4.txt" - the time of
        /// its change, and this client's id. It goes up as a file of its own.
        /// </summary>
        private void MoveAside(String      Path,
                               LocalState  Here)
        {

            var directory  = System.IO.Path.GetDirectoryName(Path)!;
            var name       = System.IO.Path.GetFileName(Path);
            var dot        = name.LastIndexOf('.');
            var extension  = dot > 0 && !Here.IsDirectory ? name[dot..] : "";
            var stem       = name[..^extension.Length];
            var time       = new DateTime(Here.IsDirectory ? DateTime.UtcNow.Ticks : Here.Ticks, DateTimeKind.Utc).ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);

            for (var number = 1; ; number++)
            {

                var aside = System.IO.Path.Combine(directory, $"{stem}.sync-conflict-{time}-{database!.ClientId}{(number > 1 ? $"-{number}" : "")}{extension}");

                if (File.Exists(aside) || Directory.Exists(aside))
                    continue;

                if (Here.IsDirectory)
                    Directory.Move(Path, aside);
                else
                    File.Move(Path, aside);

                Log(SyncLogLevel.Warning, $"'{Path}' changed here and there: the one from here is now '{System.IO.Path.GetFileName(aside)}'.");

                return;

            }

        }

        /// <summary>
        /// The directory removed, where nothing is in it that is synced - what
        /// is never synced goes with it. Whether it is gone.
        /// </summary>
        private Boolean RemoveDirectoryIfEmpty(String Path)
        {

            if (!Directory.Exists(Path))
                return true;

            var inside = Directory.EnumerateFileSystemEntries(Path).ToList();

            if (inside.Any(entry => !Ignore(System.IO.Path.GetFileName(entry)) || Directory.Exists(entry)))
                return false;

            foreach (var file in inside)
                File.Delete(file);

            Directory.Delete(Path);

            return true;

        }

        /// <summary>
        /// The name the file has on the disk, which may differ in case.
        /// </summary>
        private static String? ActualName(String Path)

            => Directory.EnumerateFileSystemEntries(System.IO.Path.GetDirectoryName(Path)!, System.IO.Path.GetFileName(Path)).
                         Select(System.IO.Path.GetFileName).
                         FirstOrDefault();

        /// <summary>
        /// Whether the path can be a file here.
        /// </summary>
        private static Boolean IsValidLocalPath(String      Rel,
                                                out String  Why)
        {

            foreach (var name in Rel.Split('/'))
            {

                if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                    (OperatingSystem.IsWindows() && (name.IndexOfAny([ '<', '>', ':', '"', '|', '?', '*' ]) >= 0 || name.EndsWith('.') || name.EndsWith(' '))))
                {
                    Why = $"'{name}' is no name a file can have here.";
                    return false;
                }

                if (OperatingSystem.IsWindows() &&
                    name.Split('.')[0].ToUpperInvariant() is "CON" or "PRN" or "AUX" or "NUL" or
                                                              "COM1" or "COM2" or "COM3" or "COM4" or "COM5" or "COM6" or "COM7" or "COM8" or "COM9" or
                                                              "LPT1" or "LPT2" or "LPT3" or "LPT4" or "LPT5" or "LPT6" or "LPT7" or "LPT8" or "LPT9")
                {
                    Why = $"'{name}' is a name Windows keeps for a device.";
                    return false;
                }

            }

            Why = "";
            return true;

        }

        #endregion

        #region (private) Log(...) / WarnOnce(...)

        private void Log(SyncLogLevel  Level,
                         String        Message)
        {
            try
            {
                Logged?.Invoke(Level, Message);
            }
            catch
            {
                // A listener that fails does not stop the sync.
            }
        }

        private void WarnOnce(String  Key,
                              String  Message)
        {
            if (warned.Add(Key))
                Log(SyncLogLevel.Warning, Message);
        }

        #endregion


        #region DisposeAsync()

        public async ValueTask DisposeAsync()
        {

            Api.Servers.Switched -= OnSwitched;

            watcher?.Dispose();
            watcher = null;

            await gate.WaitAsync().ConfigureAwait(false);
            gate.Release();

        }

        #endregion

    }

}
