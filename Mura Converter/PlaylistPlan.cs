using System.IO;
using System.Text.Json.Nodes;

namespace Mura_Converter;

/// <summary>
/// What is behind a playlist link, read before downloading it. The entries that are already saved are
/// taken out, and yt-dlp then downloads from this very list: if the playlist changes meanwhile,
/// nothing is skipped by mistake.
/// </summary>
internal sealed class PlaylistPlan
{
    // Lists inside lists: the tabs of a channel, or a page with playlists.
    private const int MaxDepth = 3;
    private const int MaxNewLists = 10;
    // Each one takes a run of yt-dlp. New lists beyond this are downloaded without looking inside; those
    // already saved are always read, or their videos would be downloaded twice.
    private const int MaxNewListsInAll = 40;
    private const int ListsAtOnce = 4;

    private readonly SavedItems saved;
    private readonly Func<string, Task<JsonObject?>> read;
    private readonly SemaphoreSlim reading = new(ListsAtOnce);
    private int newListsLeft = MaxNewListsInAll;
    private readonly HashSet<(string?, string?)> lists = new();
    private readonly Dictionary<string, (string? List, string? Title, int Index)> places = new();

    private PlaylistPlan(SavedItems saved, Func<string, Task<JsonObject?>> read)
    {
        this.saved = saved;
        this.read = read;
    }

    /// <summary>The list for yt-dlp, or null if the link has to be used: its entries are not plain links.</summary>
    public JsonObject? List { get; private set; }

    /// <summary>The title of the playlist, or null if the link is not one.</summary>
    public string? Title { get; private set; }

    /// <summary>How many files are already there.</summary>
    public int Skipped { get; private set; }

    /// <summary>How many entries were taken out; a whole list counts as one.</summary>
    public int Removed { get; private set; }

    /// <summary>One of the files that are already there.</summary>
    public string? SavedFile { get; private set; }

    /// <summary>Everything is already there.</summary>
    public bool IsDone => Skipped > 0 && List?["entries"] is JsonArray entries && entries.All(e => e == null);

    /// <summary>True for a playlist. False if it is not known: it may be a show in parts.</summary>
    public bool IsPlaylist(string? id, string? title) => lists.Contains((id, title));

    /// <summary>Where an entry is in its list.</summary>
    public (string? List, string? Title, int Index)? Find(string? url) => url != null && places.TryGetValue(url, out var place) ? place : null;

    /// <param name="read">Gives what yt-dlp says about a link without following its entries, or null.</param>
    public static async Task<PlaylistPlan?> CreateAsync(string url, SavedItems saved, Func<string, Task<JsonObject?>> read)
    {
        if (await read(url) is not { } list)
            return null;
        var plan = new PlaylistPlan(saved, read);
        if (Text(list, "_type") != "playlist")
            return plan;
        plan.Title = Text(list, "title") ?? Text(list, "id");
        await plan.AddAsync(list, depth: 1);
        if (AreLinks(list))
            plan.List = list;
        return plan;
    }

    private static string? Text(JsonNode? node, string name) =>
        node is JsonObject o && o[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;

    private static bool AreLinks(JsonObject list) =>
        list["entries"] is JsonArray entries && entries.All(e => e == null || Text(e, "_type") is "url" or "url_transparent" or "playlist");

    private async Task AddAsync(JsonObject list, int depth)
    {
        var id = Text(list, "id");
        var title = Text(list, "title");
        lists.Add((id, title));
        if (!AreLinks(list))
            return;

        var entries = (JsonArray)list["entries"]!;
        var times = entries.Select(e => Text(e, "url")).OfType<string>().GroupBy(u => u).ToDictionary(g => g.Key, g => g.Count());
        // Knowing the tabs of a channel lets each video be delivered as it comes.
        var tabs = entries.Count(e => Text(e, "ie_key") == "YoutubeTab");

        var inside = new List<(int Index, string Url, Task<JsonObject?> List)>();
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            if (Text(entry, "url") is not { } url)
                continue;
            if (saved.Find(id, url, Text(entry, "id"), times[url]) is { } file)
            {
                SavedFile ??= file;
                Skipped++;
                Removed++;
                // An empty place: the others keep their number.
                entries[i] = null;
                continue;
            }

            places.TryAdd(url, (id, title, i + 1));
            if (depth < MaxDepth && (saved.IsList(url) || newListsLeft > 0 && tabs <= MaxNewLists && Text(entry, "ie_key") == "YoutubeTab"))
            {
                if (!saved.IsList(url))
                    newListsLeft--;
                inside.Add((i, url, ReadInTurnAsync(url)));
            }
        }

        await Task.WhenAll(inside.Select(l => l.List));
        foreach (var (index, url, task) in inside)
        {
            if (await task is not { } inner || Text(inner, "_type") != "playlist" || !AreLinks(inner))
                continue;
            await AddAsync(inner, depth + 1);
            if (inner["entries"] is JsonArray { Count: > 0 } left && left.All(e => e == null))
            {
                // It is not in yt-dlp's list any more, so its own empty places do not count.
                Removed -= left.Count - 1;
                entries[index] = null;
            }
            else
            {
                entries[index] = inner;
            }
            places.Remove(url);
        }
    }

    private async Task<JsonObject?> ReadInTurnAsync(string url)
    {
        await reading.WaitAsync();
        try
        {
            return await read(url);
        }
        finally
        {
            reading.Release();
        }
    }
}
