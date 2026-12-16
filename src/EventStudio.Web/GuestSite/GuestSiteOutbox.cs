using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace EventStudio.Web.GuestSite;

/// <summary>One host action waiting to reach the guest site's room (FR-MOD-02/04): post, delete, pin or mute.</summary>
public sealed record GuestSiteOp(Guid EventId, string Kind, long? MessageId = null, string? Viewer = null, bool Muted = false);

/// <summary>
/// D-127 (review 2026-12-16, D4): the host's actions waiting for the guest site, kept in a file in the data folder until
/// the site has taken each one, so a restart or the PC turning off (D-103) doesn't lose them (a message deleted by the
/// host stayed visible to guests). In order; small (a few actions at most while the site can't be reached). A file
/// that can't be read is set aside and the queue starts empty (logged).
/// </summary>
public sealed class GuestSiteOutbox
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string _file;
    private readonly ILogger _logger;
    private readonly Lock _lock = new();
    private readonly List<GuestSiteOp> _ops;

    public GuestSiteOutbox(string file, ILogger logger)
    {
        _file = file;
        _logger = logger;
        _ops = Load();
        if (_ops.Count > 0) _logger.LogInformation("Guest site: {Count} host action(s) from before are still to be sent", _ops.Count);
    }

    public int Count { get { lock (_lock) return _ops.Count; } }

    public void Enqueue(GuestSiteOp op)
    {
        lock (_lock)
        {
            _ops.Add(op);
            Save();
        }
    }

    public bool TryPeek(out GuestSiteOp op)
    {
        lock (_lock)
        {
            op = _ops.Count > 0 ? _ops[0] : null!;
            return _ops.Count > 0;
        }
    }

    /// <summary>The site took <paramref name="op"/> (the first one): it leaves the queue.</summary>
    public void Done(GuestSiteOp op)
    {
        lock (_lock)
        {
            if (_ops.Count == 0 || !ReferenceEquals(_ops[0], op)) return;
            _ops.RemoveAt(0);
            Save();
        }
    }

    private List<GuestSiteOp> Load()
    {
        try
        {
            return File.Exists(_file) ? JsonSerializer.Deserialize<List<GuestSiteOp>>(File.ReadAllText(_file), Json) ?? [] : [];
        }
        catch (Exception ex) when (ex is JsonException or IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Guest site: could not read the waiting host actions; starting without them");
            try { File.Move(_file, _file + ".bad", overwrite: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            return [];
        }
    }

    /// <summary>Written to a new file, then moved over the old one, so a power cut leaves the old or the new list.</summary>
    private void Save()
    {
        try
        {
            if (_ops.Count == 0)
            {
                File.Delete(_file);
                return;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var tmp = _file + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_ops, Json));
            File.Move(tmp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // The action is still in memory and goes out on the next pass; only a restart before then would lose it.
            _logger.LogWarning(ex, "Guest site: could not save the waiting host actions");
        }
    }
}
