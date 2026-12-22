using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Mura_Converter;

/// <summary>A finished download, in the private folder until it is in the output folder.</summary>
/// <param name="File">Its name inside the private folder.</param>
/// <param name="Name">The final name without extension, relative to <paramref name="Folder"/>.</param>
/// <param name="Provisional">Its name while it is copied to another drive, so a half copy can be recognized.</param>
/// <param name="Record">For playlist items, the record to add them to, and the ids yt-dlp knows them by.</param>
internal sealed record Delivery(string File, string Folder, string Name, string Provisional, string? Record, string[] Ids);

/// <summary>A file that a previous session left pending: either it is now in its folder, or Error says why not.</summary>
internal sealed record Recovered(string Title, string Path, string Folder, string? Error);

/// <summary>
/// The finished downloads of one private folder that still have to reach the output folder. They are
/// written to disk before they are moved: if Mura closes, or the drive is not there, the next session
/// goes on with them instead of deleting them.
/// </summary>
internal sealed class Deliveries
{
    internal const string JournalName = "undelivered.json";
    private static readonly HashSet<string> Kept = new(StringComparer.OrdinalIgnoreCase);

    private readonly string staging;
    private readonly List<Delivery> pending;

    public Deliveries(string staging) : this(staging, new List<Delivery>())
    {
    }

    private Deliveries(string staging, List<Delivery> pending)
    {
        this.staging = staging;
        this.pending = pending;
    }

    public bool IsEmpty => pending.Count == 0;

    public string PathOf(Delivery delivery) => Path.Combine(staging, delivery.File);

    public Delivery Add(string file, string folder, string name, string? record = null, string[]? ids = null)
    {
        var delivery = new Delivery(Path.GetFileName(file), Path.GetFullPath(folder), name,
            $"mura-{Guid.NewGuid():N}.part", record, ids ?? Array.Empty<string>());
        pending.Add(delivery);
        lock (Kept)
            Kept.Add(staging);
        SaveJournal();
        return delivery;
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
                if (delivery.Record != null && delivery.Ids.Length > 0)
                    PlaylistRecord.Add(delivery.Record, delivery.Folder, delivery.Ids, path);
                SaveJournal();
                return path;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 4 && !FileNames.IsDiskFull(ex))
            {
                if (closing.WaitHandle.WaitOne(250 * attempt))
                    throw new OperationCanceledException(closing);
            }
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
                return;
            }
            using (var stream = new FileStream(journal + ".tmp", FileMode.Create, FileAccess.Write))
            {
                JsonSerializer.Serialize(stream, pending);
                stream.Flush(flushToDisk: true);
            }
            File.Move(journal + ".tmp", journal, overwrite: true);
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

    /// <summary>True if a private folder has finished files that did not reach their folder.</summary>
    public static bool HasPending(string staging)
    {
        lock (Kept)
        {
            if (Kept.Contains(staging))
                return true;
        }
        return File.Exists(Path.Combine(staging, JournalName));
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
                if (Kept.Contains(staging))
                    continue;
            }
            var journal = Path.Combine(staging, JournalName);
            if (!File.Exists(journal))
                continue;

            List<Delivery> pending;
            try
            {
                pending = (JsonSerializer.Deserialize<List<Delivery>>(File.ReadAllText(journal)) ?? new()).Where(IsValid).ToList();
            }
            catch (Exception ex)
            {
                // Nothing is deleted: there may be finished files here.
                ErrorLog.Write(ex);
                result.Add(new Recovered("Unfinished downloads", staging, "", "The list of pending files could not be read."));
                continue;
            }

            var deliveries = new Deliveries(staging, pending);
            foreach (var delivery in pending.ToArray())
            {
                DeleteHalfCopy(delivery);
                var title = Path.GetFileName(delivery.Name);
                if (!File.Exists(deliveries.PathOf(delivery)))
                {
                    // It got there, and Mura was closed before it could write it down.
                    pending.Remove(delivery);
                    continue;
                }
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

    private static bool IsValid(Delivery? d) =>
        d is { File.Length: > 0, Folder: not null, Name.Length: > 0, Provisional: not null, Ids: not null } &&
        Path.GetFileName(d.File) == d.File && Path.IsPathFullyQualified(d.Folder);

    private static void DeleteHalfCopy(Delivery delivery)
    {
        try
        {
            if (delivery.Provisional.StartsWith("mura-") && delivery.Provisional.EndsWith(".part"))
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
