using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Mura_Converter;

/// <summary>A finished download, in the private folder until it is in the output folder.</summary>
/// <param name="File">Its name inside the private folder.</param>
/// <param name="Name">The final name without extension, relative to <paramref name="Folder"/>.</param>
/// <param name="Provisional">Its name while it is copied to another drive, so a half copy can be recognized.</param>
/// <param name="Record">For playlist items, the record to add them to, and their place in the playlist.</param>
internal sealed record Delivery(string File, string Folder, string Name, string Provisional, string? Record = null, PlaylistItem? Item = null);

/// <summary>
/// A file that a previous session left pending: either it is now in its folder, or Error says why not.
/// Without a folder, Path is that of a pending list that could not be read.
/// </summary>
internal sealed record Recovered(string Title, string Path, string Folder, string? Error);

/// <summary>
/// The finished downloads of one private folder that still have to reach the output folder. They are
/// written to disk before they are moved: if Mura closes, or the drive is not there, the next session
/// goes on with them instead of deleting them.
/// </summary>
internal sealed class Deliveries
{
    internal const string JournalName = "undelivered.json";
    // The files that were on the list at some time: yt-dlp's own list also names them, but they are not news.
    internal const string ListedName = "listed.txt";
    private static readonly HashSet<string> Kept = new(StringComparer.OrdinalIgnoreCase);
    // The private folders of this session: their files are saved by their own downloads.
    private static readonly HashSet<string> Own = new(StringComparer.OrdinalIgnoreCase);
    // Files that could not be delivered, and their size.
    private static readonly Dictionary<string, long> Stuck = new(StringComparer.OrdinalIgnoreCase);
    private static readonly object Resolving = new();
    private static readonly string[] PartialExtensions = { ".part", ".ytdl", ".temp", ".tmp", ".aria2" };

    private readonly string staging;
    private readonly List<Delivery> pending;
    // Waiting for the list of pending files to be really written.
    private readonly List<string> toMark = new();

    public Deliveries(string staging) : this(staging, new List<Delivery>())
    {
        lock (Kept)
            Own.Add(staging);
    }

    private Deliveries(string staging, List<Delivery> pending)
    {
        this.staging = staging;
        this.pending = pending;
    }

    public bool IsEmpty => pending.Count == 0;

    public string PathOf(Delivery delivery) => Path.Combine(staging, delivery.File);

    private static string NewProvisional() => $"mura-{Guid.NewGuid():N}.part";

    /// <summary>
    /// Puts a file on the list, or changes its place there. In the same step takes off the ones it
    /// <paramref name="replaces"/>: the parts of a show, once they are joined.
    /// </summary>
    public Delivery Add(string file, string folder, string name, string? record = null, PlaylistItem? item = null, IEnumerable<string>? replaces = null)
    {
        var delivery = new Delivery(Path.GetFileName(file), Path.GetFullPath(folder), name, NewProvisional(), record, item);
        TakeOff((replaces ?? Array.Empty<string>()).Append(file));
        pending.Add(delivery);
        lock (Kept)
            Kept.Add(staging);
        toMark.Add(delivery.File);
        SaveJournal();
        return delivery;
    }

    /// <summary>Takes files off the list because they are not wanted.</summary>
    public void Forget(IEnumerable<string> files)
    {
        TakeOff(files);
        SaveJournal();
    }

    private void TakeOff(IEnumerable<string> files)
    {
        var names = files.Select(Path.GetFileName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        pending.RemoveAll(d => names.Contains(d.File));
    }

    /// <summary>Only after writing the list: a file that is in neither place is looked for in yt-dlp's.</summary>
    private void MarkListed()
    {
        if (toMark.Count == 0)
            return;
        try
        {
            using var stream = new FileStream(Path.Combine(staging, ListedName), FileMode.Append, FileAccess.Write);
            stream.Write(System.Text.Encoding.UTF8.GetBytes(string.Concat(toMark.Select(f => f + "\n"))));
            stream.Flush(flushToDisk: true);
            toMark.Clear();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // At worst the next session saves something twice.
            ErrorLog.Write(ex);
        }
    }

    /// <summary>
    /// Moves the file to its folder and returns its final path. A file another program has open, or a
    /// network that fails for a moment, gets a few more tries. If it can't be, the file stays here.
    /// </summary>
    public string Deliver(Delivery delivery, CancellationToken closing)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                var path = FileNames.MoveToFreeName(PathOf(delivery), delivery.Folder, delivery.Name, delivery.Provisional, closing);
                pending.Remove(delivery);
                if (delivery is { Record: { } record, Item: { } item })
                    PlaylistRecord.Add(record, item, path);
                SaveJournal();
                lock (Stuck)
                    Stuck.Remove(PathOf(delivery));
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4 && !FileNames.IsDiskFull(ex))
            {
                if (closing.WaitHandle.WaitOne(250 * attempt))
                    throw new OperationCanceledException(closing);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var file = new FileInfo(PathOf(delivery));
                lock (Stuck)
                    Stuck[file.FullName] = file.Exists ? file.Length : 0;
                throw;
            }
        }
    }

    /// <summary>The size of the files that could not be delivered.</summary>
    public static long StuckBytes
    {
        get
        {
            lock (Stuck)
                return Stuck.Values.Sum();
        }
    }

    private void SaveJournal()
    {
        try
        {
            var journal = Path.Combine(staging, JournalName);
            if (pending.Count == 0)
            {
                File.Delete(journal);
                lock (Kept)
                    Kept.Remove(staging);
                MarkListed();
                return;
            }
            using (var stream = new FileStream(journal + ".tmp", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, pending);
                stream.Flush(flushToDisk: true);
            }
            File.Move(journal + ".tmp", journal, overwrite: true);
            MarkListed();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept still protects the folder in this session.
            ErrorLog.Write(ex);
        }
    }

    /// <summary>Deletes the private folder, except for finished files that could not be moved.</summary>
    public void Clean()
    {
        if (IsEmpty)
        {
            DeleteFolder(staging);
            return;
        }

        var keep = pending.Select(d => d.File).Append(JournalName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.GetFiles(staging).Where(f => !keep.Contains(Path.GetFileName(f))))
        {
            try { File.Delete(file); } catch { /* deleted with the folder, later */ }
        }
    }

    /// <summary>Deletes a file that could not be delivered, because the user does not want it.</summary>
    public static void Discard(string file) => Resolve(file, (deliveries, delivery) =>
    {
        File.Delete(file);
        deliveries.pending.Remove(delivery);
        deliveries.SaveJournal();
        lock (Stuck)
            Stuck.Remove(file);
        return file;
    });

    /// <summary>
    /// Sends a file that could not be delivered to another folder, and returns its final path. If it
    /// fails too, that is the folder where the next session will try.
    /// </summary>
    public static string SendTo(string file, string folder, CancellationToken closing) => Resolve(file, (deliveries, delivery) =>
    {
        var moved = delivery with { Folder = Path.GetFullPath(folder), Provisional = NewProvisional(), Record = null, Item = null };
        deliveries.pending[deliveries.pending.IndexOf(delivery)] = moved;
        deliveries.SaveJournal();
        return deliveries.Deliver(moved, closing);
    });

    private static string Resolve(string file, Func<Deliveries, Delivery, string> action)
    {
        lock (Resolving)
        {
            var staging = Path.GetDirectoryName(file)!;
            var pending = ReadJournal(staging);
            var deliveries = new Deliveries(staging, pending);
            var result = action(deliveries, pending.Find(d => deliveries.PathOf(d) == file) ??
                throw new FileNotFoundException("That download is not pending any more."));
            deliveries.Clean();
            return result;
        }
    }

    /// <summary>True if a private folder has finished files that did not reach their folder.</summary>
    public static bool HasPending(string staging)
    {
        lock (Kept)
        {
            if (Kept.Contains(staging))
                return true;
        }
        return File.Exists(Path.Combine(staging, JournalName)) || HasUnlisted(staging);
    }

    private static bool HasUnlisted(string staging)
    {
        try
        {
            return Unlisted(staging).Any();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Not deleted without knowing.
            return true;
        }
    }

    /// <summary>
    /// What yt-dlp finished and Mura did not have time to put on the list, because it was killed. Only
    /// files that yt-dlp wrote down as finished: never partial ones.
    /// </summary>
    private static IEnumerable<DownloadSession.LoggedFile> Unlisted(string staging)
    {
        var listed = Path.Combine(staging, ListedName);
        var known = (File.Exists(listed) ? File.ReadAllLines(listed) : Array.Empty<string>()).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return DownloadSession.ReadLoggedFiles(staging)
            .Where(f => !known.Contains(Path.GetFileName(f.Path)) && File.Exists(Path.Combine(staging, Path.GetFileName(f.Path))));
    }

    private static List<Delivery> ReadPending(string staging)
    {
        var pending = File.Exists(Path.Combine(staging, JournalName)) ? ReadJournal(staging) : new();
        foreach (var file in Unlisted(staging).ToList())
        {
            if (pending.Any(d => d.File.Equals(Path.GetFileName(file.Path), StringComparison.OrdinalIgnoreCase)))
                continue;
            var delivery = file.Folder == null ? null : new Delivery(Path.GetFileName(file.Path), file.Folder, file.Name, NewProvisional());
            if (!IsValid(delivery) || !Path.Combine(staging, delivery!.File).Equals(file.Path, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"The list of finished files in {staging} is damaged.");
            pending.Add(delivery);
        }
        return pending;
    }

    /// <summary>Finishes what an earlier session left pending. Slow if it goes to another drive.</summary>
    public static List<Recovered> Recover(string tempDir, CancellationToken closing)
    {
        var result = new List<Recovered>();
        if (!Directory.Exists(tempDir))
            return result;

        foreach (var staging in Directory.GetDirectories(tempDir))
        {
            // Not those of this session.
            lock (Kept)
            {
                if (Own.Contains(staging) || Kept.Contains(staging))
                    continue;
            }
            if (!HasPending(staging))
                continue;

            List<Delivery> pending;
            try
            {
                pending = ReadPending(staging);
            }
            catch (Exception ex)
            {
                // Nothing is touched: there may be finished files here.
                ErrorLog.Write(ex);
                result.Add(new Recovered("Unfinished downloads", staging, "", "The list of pending files is damaged."));
                continue;
            }

            var deliveries = new Deliveries(staging, pending);
            deliveries.SaveJournal();
            foreach (var delivery in pending.ToArray())
            {
                var title = Path.GetFileName(delivery.Name);
                if (!File.Exists(deliveries.PathOf(delivery)))
                {
                    // It got there, and Mura was closed before it could write it down.
                    pending.Remove(delivery);
                    continue;
                }
                DeleteHalfCopy(delivery);
                try
                {
                    result.Add(new Recovered(title, deliveries.Deliver(delivery, closing), delivery.Folder, null));
                }
                catch (OperationCanceledException)
                {
                    return result;
                }
                catch (Exception ex)
                {
                    result.Add(new Recovered(title, deliveries.PathOf(delivery), delivery.Folder, ex.Message));
                }
            }
            deliveries.SaveJournal();
            deliveries.Clean();
        }
        return result;
    }

    /// <summary>The pending files of a private folder. Throws unless all of the list is as Mura writes it.</summary>
    private static List<Delivery> ReadJournal(string staging)
    {
        var pending = JsonSerializer.Deserialize<List<Delivery>>(File.ReadAllText(Path.Combine(staging, JournalName)));
        return pending is { Count: > 0 } && pending.All(IsValid) &&
               pending.DistinctBy(d => d.File, StringComparer.OrdinalIgnoreCase).Count() == pending.Count
            ? pending
            : throw new InvalidDataException($"The list of pending files in {staging} is damaged.");
    }

    /// <summary>
    /// What the list says is used to delete and write files, so nothing is accepted that Mura would not
    /// have written.
    /// </summary>
    internal static bool IsValid(Delivery? d)
    {
        try
        {
            return d is { File: not null, Folder: not null, Name: not null, Provisional: not null } &&
                   Regex.IsMatch(d.File, @"\A(joined-)?[0-9]{5,}\.[A-Za-z0-9_-]{1,40}\z") &&
                   !PartialExtensions.Contains(Path.GetExtension(d.File).ToLowerInvariant()) &&
                   Regex.IsMatch(d.Provisional, @"\Amura-[0-9a-f]{32}\.part\z") &&
                   Path.IsPathFullyQualified(d.Folder) && Path.GetFullPath(d.Folder) == d.Folder &&
                   !d.Folder.Split('\\', '/').Contains("..") && !d.Folder.StartsWith(@"\\.\") &&
                   FileNames.IsName(d.Name) &&
                   (d.Record == null || PlaylistRecord.IsRecordPath(d.Record)) &&
                   (d.Item == null || PlaylistRecord.IsValid(d.Item));
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    private static void DeleteHalfCopy(Delivery delivery)
    {
        try
        {
            File.Delete(FileNames.ProvisionalPath(delivery.Folder, delivery.Name, delivery.Provisional));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The drive may be missing; the delivery itself will tell.
        }
    }

    public static void DeleteFolder(string folder)
    {
        // A program that was just stopped can hold its files for a moment.
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                Directory.Delete(folder, recursive: true);
                return;
            }
            catch (DirectoryNotFoundException)
            {
                return;
            }
            catch
            {
                Thread.Sleep(100);
            }
        }
        // CleanTemp tries again when the queue ends.
    }
}
