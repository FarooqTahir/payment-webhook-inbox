using System.Text.Json;
using System.Text.Json.Serialization;

namespace WebhookInbox.Api.Inbox;

public enum InboxStatus
{
    Pending,
    Retrying,
    Processed,
    Ignored,
    Dead,
}

/// <summary>One webhook delivery as received, plus its processing state.</summary>
public sealed record InboxEvent
{
    public required string Provider { get; init; }
    public required string EventId { get; init; }
    public required string Payload { get; init; }
    public required DateTimeOffset ReceivedAt { get; init; }
    public InboxStatus Status { get; init; } = InboxStatus.Pending;
    public int Attempts { get; init; }
    public DateTimeOffset? NextAttemptAt { get; init; }
    public DateTimeOffset? ProcessedAt { get; init; }
    public string? LastError { get; init; }
    public string? Note { get; init; }
}

public interface IInboxStore
{
    /// <summary>Stores the event if its ID is new. Returns false for a duplicate delivery.</summary>
    Task<bool> TryAddAsync(InboxEvent inboxEvent, CancellationToken ct = default);

    Task UpdateAsync(InboxEvent inboxEvent, CancellationToken ct = default);

    Task<InboxEvent?> GetAsync(string provider, string eventId, CancellationToken ct = default);

    Task<IReadOnlyList<InboxEvent>> ListAsync(CancellationToken ct = default);
}

/// <summary>
/// Durable inbox on disk: one JSON file per event under {root}/{provider}/{eventId}.json.
/// A new event is written to a temp file and moved into place without overwrite, so two
/// concurrent deliveries of the same event cannot both be accepted.
/// </summary>
public sealed class FileInboxStore : IInboxStore
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly string _root;

    public FileInboxStore(string root)
    {
        _root = root;
        Directory.CreateDirectory(_root);
    }

    public async Task<bool> TryAddAsync(InboxEvent inboxEvent, CancellationToken ct = default)
    {
        var path = PathFor(inboxEvent.Provider, inboxEvent.EventId);
        if (File.Exists(path))
        {
            return false;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temp = await WriteTempAsync(path, inboxEvent, ct);
        try
        {
            File.Move(temp, path, overwrite: false);
            return true;
        }
        catch (IOException) when (File.Exists(path))
        {
            File.Delete(temp);
            return false;
        }
    }

    public async Task UpdateAsync(InboxEvent inboxEvent, CancellationToken ct = default)
    {
        var path = PathFor(inboxEvent.Provider, inboxEvent.EventId);
        var temp = await WriteTempAsync(path, inboxEvent, ct);
        File.Move(temp, path, overwrite: true);
    }

    public async Task<InboxEvent?> GetAsync(string provider, string eventId, CancellationToken ct = default)
    {
        var path = PathFor(provider, eventId);
        return File.Exists(path) ? await ReadAsync(path, ct) : null;
    }

    public async Task<IReadOnlyList<InboxEvent>> ListAsync(CancellationToken ct = default)
    {
        var events = new List<InboxEvent>();
        foreach (var file in Directory.EnumerateFiles(_root, "*.json", SearchOption.AllDirectories))
        {
            if (await ReadAsync(file, ct) is { } e)
            {
                events.Add(e);
            }
        }

        return events.OrderBy(e => e.ReceivedAt).ThenBy(e => e.EventId, StringComparer.Ordinal).ToList();
    }

    private string PathFor(string provider, string eventId) =>
        Path.Combine(_root, Safe(provider), Safe(eventId) + ".json");

    private static string Safe(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(value.Select(c => invalid.Contains(c) || c == '.' ? '_' : c).ToArray());
        return cleaned.Length == 0 ? "_" : cleaned;
    }

    private static async Task<string> WriteTempAsync(string finalPath, InboxEvent inboxEvent, CancellationToken ct)
    {
        var temp = finalPath + $".{Guid.NewGuid():N}.tmp";
        await using (var stream = File.Create(temp))
        {
            await JsonSerializer.SerializeAsync(stream, inboxEvent, Json, ct);
        }

        return temp;
    }

    private static async Task<InboxEvent?> ReadAsync(string path, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        return await JsonSerializer.DeserializeAsync<InboxEvent>(stream, Json, ct);
    }
}
