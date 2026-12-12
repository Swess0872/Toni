using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Toni.Api.Hubs;
using Toni.Api.Push;

namespace Toni.Api.Data;

/// <summary>
/// When an open vote ends: as soon as a third of everyone who can vote has voted (at least two),
/// or when its time is up. Admins can close it at any time.
/// </summary>
public static class VoteRules
{
    /// <summary>People who can vote: active and with a login.</summary>
    public static Task<List<Guid>> VotersAsync(ToniDb db, CancellationToken ct = default) =>
        db.People.Where(p => p.Active && db.Users.Any(u => u.PersonId == p.Id)).Select(p => p.Id).ToListAsync(ct);

    /// <summary>
    /// Ballots after which a vote is counted without waiting for its time to run out: a third of
    /// the voters, rounded up, but at least two, so nobody decides a vote alone.
    /// </summary>
    public static int Quorum(int voters) => Math.Clamp((voters + 2) / 3, Math.Min(2, Math.Max(voters, 1)), Math.Max(voters, 1));

    /// <summary>True once enough people voted, so the vote need not wait for its time to run out.</summary>
    public static bool IsDecided(Vote vote, IReadOnlyCollection<Guid> voters) =>
        vote.Ballots.Count >= Quorum(voters.Count);

    /// <summary>Counts the ballots and closes the vote; a strike needs more ja than nein. Caller saves.</summary>
    public static void Close(ToniDb db, Vote vote, DateTimeOffset now)
    {
        var ja = vote.Ballots.Count(b => b.Choice == "ja");
        var nein = vote.Ballots.Count - ja;
        vote.Status = ja > nein ? VoteStatus.Angenommen : VoteStatus.Abgelehnt;
        vote.ResolvedAt = now;
        if (vote.Status != VoteStatus.Angenommen) return;
        for (var i = 0; i < vote.Count; i++)
        {
            db.Strikes.Add(new Strike
            {
                PersonId = vote.PersonId, PeriodId = vote.PeriodId, Reason = vote.Reason, Source = StrikeSource.Abstimmung, CreatedAt = now,
                CreatedBy = vote.CreatedBy,
            });
        }
    }
}

/// <summary>
/// Closes votes whose time is up, so nobody has to evaluate them by hand, and reminds
/// those who have not voted shortly before.
/// </summary>
public class VoteKeeper(IServiceScopeFactory scopes, IHubContext<StateHub> hub, PushService push, IHostEnvironment env, ILogger<VoteKeeper> log)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        if (env.IsEnvironment("Testing")) return;
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        do
        {
            try
            {
                var now = DateTimeOffset.UtcNow;
                await RemindAsync(now, stop);
                if (await CloseDueAsync(now, stop) > 0)
                    await hub.Clients.All.SendAsync(StateHub.Changed, stop);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning(e, "Abgelaufene Abstimmungen konnten nicht ausgewertet werden");
            }
        } while (await timer.WaitForNextTickAsync(stop));
    }

    /// <summary>Closes every open vote that ended before <paramref name="now"/>. Returns how many.</summary>
    public async Task<int> CloseDueAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ToniDb>();
        // Filtered in memory: SQLite (tests) cannot compare DateTimeOffset; there are only a few open votes.
        var open = await db.Votes.Include(v => v.Ballots).Where(v => v.Status == VoteStatus.Offen).ToListAsync(ct);
        var due = open.Where(v => v.EndsAt <= now).ToList();
        foreach (var vote in due) VoteRules.Close(db, vote, now);
        if (due.Count > 0)
        {
            await db.SaveChangesAsync(ct);
            log.LogInformation("{Count} abgelaufene Abstimmung(en) ausgewertet", due.Count);
            foreach (var vote in due) await push.VoteClosedAsync(db, vote, ct);
        }
        return due.Count;
    }

    /// <summary>How long before its end a vote reminds those who have not voted.</summary>
    public static readonly TimeSpan RemindBefore = TimeSpan.FromMinutes(30);

    /// <summary>Sends the "ends soon" push once per open vote. Returns how many votes reminded.</summary>
    public async Task<int> RemindAsync(DateTimeOffset now, CancellationToken ct = default)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ToniDb>();
        var open = await db.Votes.Include(v => v.Ballots).Where(v => v.Status == VoteStatus.Offen && !v.Reminded).ToListAsync(ct);
        var due = open.Where(v => v.EndsAt - RemindBefore <= now && v.EndsAt > now).ToList();
        foreach (var vote in due) vote.Reminded = true;
        if (due.Count == 0) return 0;
        await db.SaveChangesAsync(ct);
        foreach (var vote in due) await push.VoteEndsSoonAsync(db, vote, ct);
        return due.Count;
    }
}
