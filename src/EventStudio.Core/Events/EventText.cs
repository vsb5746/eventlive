using System.Globalization;
using System.Text;

namespace EventStudio.Core.Events;

/// <summary>Slugs (FR-EVT-03), time zones (NFR-11) and the "Copy invite" text (FR-EVT-06).</summary>
public static class EventText
{
    /// <summary>Lowercase ASCII, words joined by '-', max 40 chars. Never empty.</summary>
    public static string Slugify(string title)
    {
        var normalized = title.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder();
        var dash = false;
        foreach (var ch in normalized)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            var c = char.ToLowerInvariant(ch);
            if (char.IsAsciiLetterOrDigit(c))
            {
                sb.Append(c);
                dash = false;
            }
            else if (!dash && sb.Length > 0)
            {
                sb.Append('-');
                dash = true;
            }
            if (sb.Length >= 40) break;
        }
        var slug = sb.ToString().Trim('-');
        return slug.Length == 0 ? "event" : slug;
    }

    /// <summary>Resolves an IANA (or Windows) id; falls back to the system zone.</summary>
    public static TimeZoneInfo FindZone(string? id)
    {
        if (!string.IsNullOrWhiteSpace(id))
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (TimeZoneNotFoundException) { }
            catch (InvalidTimeZoneException) { }
        }
        return TimeZoneInfo.Local;
    }

    /// <summary>The system zone as an IANA id (Windows reports Windows ids).</summary>
    public static string SystemIanaZoneId()
    {
        var local = TimeZoneInfo.Local;
        if (local.HasIanaId) return local.Id;
        return TimeZoneInfo.TryConvertWindowsIdToIanaId(local.Id, out var iana) ? iana : "Australia/Sydney";
    }

    public static DateTime ToLocal(DateTime utc, string timeZoneId) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), FindZone(timeZoneId));

    public static DateTime ToUtc(DateTime local, string timeZoneId) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), FindZone(timeZoneId));

    public static string FormatWhen(LiveEvent e, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.GetCultureInfo("en-AU");
        var local = ToLocal(e.StartsAtUtc, e.TimeZoneId);
        var zone = FindZone(e.TimeZoneId);
        var abbrev = zone.IsDaylightSavingTime(local) ? zone.DaylightName : zone.StandardName;
        return $"{local.ToString("dddd d MMMM yyyy, h:mm tt", culture)} ({abbrev})";
    }

    /// <summary>Ready-to-paste text for WhatsApp/SMS/email (FR-EVT-06).</summary>
    public static string Invite(LiveEvent e, string link, string? pin, string? businessName)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"You're invited to watch \"{e.Title}\" live!");
        sb.AppendLine();
        sb.AppendLine($"📅 {FormatWhen(e)}");
        sb.AppendLine($"▶️ {link}");
        if (!string.IsNullOrEmpty(pin)) sb.AppendLine($"🔒 PIN: {pin}");
        sb.AppendLine();
        sb.AppendLine("Open the link on your phone, tablet or computer – no app or account needed. " +
                      "If you can't make it live, the same link shows the replay afterwards.");
        if (!string.IsNullOrWhiteSpace(businessName)) sb.Append($"– {businessName}");
        return sb.ToString().TrimEnd();
    }
}
