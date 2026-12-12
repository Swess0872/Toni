using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Toni.Api.Data;
using WebPush;

namespace Toni.Api.Push;

/// <summary>What the service worker shows. <see cref="Tag"/> replaces an older notification with the same tag.</summary>
public record PushNote(string Title, string Body, string Tag, string Url = "/");

/// <summary>Delivers one notification to one browser. Swapped for a fake in tests.</summary>
public interface IPushSender
{
    /// <summary>False if the browser unsubscribed, so the device can be forgotten.</summary>
    Task<bool> SendAsync(PushDevice device, string payload, CancellationToken ct);
}

public class WebPushSender(IOptions<ToniOptions> options) : IPushSender
{
    readonly WebPushClient _client = new();

    public async Task<bool> SendAsync(PushDevice device, string payload, CancellationToken ct)
    {
        var o = options.Value;
        var vapid = new VapidDetails(o.VapidSubject, o.VapidPublicKey, o.VapidPrivateKey);
        try
        {
            await _client.SendNotificationAsync(new PushSubscription(device.Endpoint, device.P256dh, device.Auth), payload, vapid, ct);
            return true;
        }
        catch (WebPushException e) when (e.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone)
        {
            return false;
        }
    }
}

/// <summary>
/// Decides who gets which notification and sends them in the background, so a request
/// never waits for the push services. Does nothing while no VAPID keys are configured.
/// </summary>
public class PushService(IServiceScopeFactory scopes, IPushSender sender, IOptions<ToniOptions> options, ILogger<PushService> log)
    : BackgroundService
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly string[] Months =
        ["Januar", "Februar", "März", "April", "Mai", "Juni", "Juli", "August", "September", "Oktober", "November", "Dezember"];

    readonly Channel<(PushDevice Device, string Payload)> _queue = Channel.CreateUnbounded<(PushDevice, string)>();

    public bool Enabled => !string.IsNullOrEmpty(options.Value.VapidPublicKey) && !string.IsNullOrEmpty(options.Value.VapidPrivateKey);

    public static IReadOnlyList<string> ParseMuted(string muted) =>
        muted.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // ---- Events ----------------------------------------------------------------

    public Task VoteStartedAsync(ToniDb db, Vote vote, CancellationToken ct = default) =>
        GuardAsync(() => VoteStartedCoreAsync(db, vote, ct));

    async Task VoteStartedCoreAsync(ToniDb db, Vote vote, CancellationToken ct)
    {
        var target = await NameAsync(db, vote.PersonId, ct);
        var by = vote.CreatedBy is { } c ? await NameAsync(db, c, ct) : null;
        var what = vote.Count == 2 ? "Doppelstrich" : "Strich";
        await NotifyAsync(db, PushKind.Abstimmung,
            new PushNote($"{what} für {target}?", $"„{vote.Reason}“{(by is null ? "" : $" — {by} fragt")}. Abstimmen bis {Time(vote.EndsAt)}.", $"vote-{vote.Id}"),
            await VoteRules.VotersAsync(db, ct), except: vote.CreatedBy, ct);
    }

    public Task VoteEndsSoonAsync(ToniDb db, Vote vote, CancellationToken ct = default) =>
        GuardAsync(() => VoteEndsSoonCoreAsync(db, vote, ct));

    async Task VoteEndsSoonCoreAsync(ToniDb db, Vote vote, CancellationToken ct)
    {
        var target = await NameAsync(db, vote.PersonId, ct);
        var missing = (await VoteRules.VotersAsync(db, ct)).Where(id => vote.Ballots.All(b => b.PersonId != id)).ToList();
        await NotifyAsync(db, PushKind.Erinnerung,
            new PushNote($"Noch nicht abgestimmt: {target}", $"Die Abstimmung „{vote.Reason}“ endet um {Time(vote.EndsAt)}.", $"vote-{vote.Id}"),
            missing, ct: ct);
    }

    public Task VoteClosedAsync(ToniDb db, Vote vote, CancellationToken ct = default) =>
        GuardAsync(() => VoteClosedCoreAsync(db, vote, ct));

    async Task VoteClosedCoreAsync(ToniDb db, Vote vote, CancellationToken ct)
    {
        var target = await NameAsync(db, vote.PersonId, ct);
        var ja = vote.Ballots.Count(b => b.Choice == "ja");
        var nein = vote.Ballots.Count - ja;
        var title = vote.Status == VoteStatus.Angenommen
            ? $"{(vote.Count == 2 ? "Doppelstrich" : "Strich")} für {target}!"
            : $"Freispruch für {target}";
        await NotifyAsync(db, PushKind.Ergebnis, new PushNote(title, $"„{vote.Reason}“ — Ja {ja} : {nein} Nein", $"vote-{vote.Id}"), ct: ct);
    }

    public Task StruckAsync(ToniDb db, Strike strike, int count, CancellationToken ct = default) =>
        GuardAsync(() => StruckCoreAsync(db, strike, count, ct));

    async Task StruckCoreAsync(ToniDb db, Strike strike, int count, CancellationToken ct)
    {
        await NotifyAsync(db, PushKind.Strich,
            new PushNote(count == 2 ? "Du hast einen Doppelstrich!" : "Du hast einen Strich!", $"„{strike.Reason}“", $"strike-{strike.Id}"),
            [strike.PersonId], ct: ct);
    }

    /// <summary>Announces who had the most strikes in <paramref name="month"/>, if anybody had one.</summary>
    public Task MonthWonAsync(ToniDb db, Period month, CancellationToken ct = default) =>
        GuardAsync(() => MonthWonCoreAsync(db, month, ct));

    async Task MonthWonCoreAsync(ToniDb db, Period month, CancellationToken ct)
    {
        var counts = await db.Strikes.Where(s => s.PeriodId == month.Id).GroupBy(s => s.PersonId)
            .Select(g => new { PersonId = g.Key, Count = g.Count() }).ToListAsync(ct);
        if (counts.Count == 0) return;
        var max = counts.Max(c => c.Count);
        var ids = counts.Where(c => c.Count == max).Select(c => c.PersonId).ToList();
        var names = await db.People.Where(p => ids.Contains(p.Id)).Select(p => p.Name).ToListAsync(ct);
        var label = month.Month is { } m ? $"{Months[m]} {month.Year}" : month.Label ?? "";
        await NotifyAsync(db, PushKind.Monat,
            new PushNote($"Toni {label}: {string.Join(" & ", names.Order())}", $"Mit {max} {(max == 1 ? "Strich" : "Strichen")}. Neuer Monat, neues Glück.", $"month-{month.Id}"),
            ct: ct);
    }

    // ---- Delivery --------------------------------------------------------------

    /// <summary>A notification is a side effect: when it fails, the change it reports must still succeed.</summary>
    async Task GuardAsync(Func<Task> notify)
    {
        if (!Enabled) return;
        try
        {
            await notify();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log.LogWarning(e, "Push-Nachrichten konnten nicht vorbereitet werden");
        }
    }

    /// <summary>
    /// Queues <paramref name="note"/> for every device of the logins of <paramref name="persons"/>
    /// (all logins when null), except <paramref name="except"/> and those who switched <paramref name="kind"/> off.
    /// </summary>
    async Task NotifyAsync(ToniDb db, string kind, PushNote note, IReadOnlyCollection<Guid>? persons = null, Guid? except = null,
        CancellationToken ct = default)
    {
        var rows = await (from d in db.PushDevices
                          join u in db.Users on d.UserId equals u.Id
                          select new { Device = d, u.PersonId, u.MutedPush }).AsNoTracking().ToListAsync(ct);
        var payload = JsonSerializer.Serialize(note, Json);
        foreach (var r in rows)
        {
            if (persons is not null && (r.PersonId is not { } pid || !persons.Contains(pid))) continue;
            if (except is not null && r.PersonId == except) continue;
            if (ParseMuted(r.MutedPush).Contains(kind)) continue;
            _queue.Writer.TryWrite((r.Device, payload));
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        await foreach (var (device, payload) in _queue.Reader.ReadAllAsync(stop))
        {
            try
            {
                if (await sender.SendAsync(device, payload, stop)) continue;
                using var scope = scopes.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<ToniDb>();
                await db.PushDevices.Where(d => d.Id == device.Id).ExecuteDeleteAsync(stop);
                log.LogInformation("Abgemeldetes Push-Gerät entfernt");
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Push-Nachricht konnte nicht gesendet werden");
            }
        }
    }

    static async Task<string> NameAsync(ToniDb db, Guid personId, CancellationToken ct) =>
        await db.People.Where(p => p.Id == personId).Select(p => p.Name).FirstOrDefaultAsync(ct) ?? "—";

    /// <summary>Local wall-clock time (the pod runs with TZ=Europe/Zurich). Invariant culture: the API runs
    /// in globalization-invariant mode, where asking for de-CH throws.</summary>
    static string Time(DateTimeOffset at) => at.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);
}
