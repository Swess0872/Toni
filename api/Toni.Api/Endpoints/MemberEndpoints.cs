using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Toni.Api.Auth;
using Toni.Api.Contracts;
using Toni.Api.Data;
using Toni.Api.Push;

namespace Toni.Api.Endpoints;

public static class MemberEndpoints
{
    const int MaxAvatarLength = 400_000;

    public static void MapMember(this RouteGroupBuilder api)
    {
        // A double strike (count 2) adds two strikes at once; the answer is the first.
        api.MapPost("/strikes", async (StrikeRequest req, ToniDb db, HttpContext http, PushService push) =>
        {
            if (Http.CleanReason(req.Reason) is not { } reason) return Http.Error(Http.ReasonError);
            if (StrikeCount(req) is not { } count) return Http.Error(CountError);
            if (!await db.People.AnyAsync(p => p.Id == req.PersonId && p.Active)) return Http.NotFound("Person");
            if (!await db.Periods.AnyAsync(p => p.Id == req.PeriodId)) return Http.NotFound("Zeitraum");
            var now = DateTimeOffset.UtcNow;
            var by = CurrentUser.Get(http).PersonId;
            var strikes = Enumerable.Range(0, count)
                .Select(_ => new Strike { PersonId = req.PersonId, PeriodId = req.PeriodId, Reason = reason, CreatedAt = now, CreatedBy = by })
                .ToList();
            db.Strikes.AddRange(strikes);
            await db.SaveChangesAsync();
            await push.StruckAsync(db, strikes[0], count);
            return Results.Ok(StrikeDto.From(strikes[0]));
        });

        api.MapPost("/votes", async (StrikeRequest req, ToniDb db, HttpContext http, IOptions<ToniOptions> o, PushService push) =>
        {
            if (Http.CleanReason(req.Reason) is not { } reason) return Http.Error(Http.ReasonError);
            if (StrikeCount(req) is not { } count) return Http.Error(CountError);
            if (!await db.People.AnyAsync(p => p.Id == req.PersonId && p.Active)) return Http.NotFound("Person");
            if (!await db.Periods.AnyAsync(p => p.Id == req.PeriodId)) return Http.NotFound("Zeitraum");
            var now = DateTimeOffset.UtcNow;
            var vote = new Vote
            {
                PersonId = req.PersonId, PeriodId = req.PeriodId, Reason = reason, Count = count,
                CreatedBy = CurrentUser.Get(http).PersonId,
                CreatedAt = now, EndsAt = now.AddHours(Math.Max(o.Value.VoteHours, 1)),
            };
            db.Votes.Add(vote);
            await db.SaveChangesAsync();
            await push.VoteStartedAsync(db, vote);
            return Results.Ok(VoteDto.From(vote));
        });

        // The ballot that reaches the quorum (see VoteRules) closes the vote.
        api.MapPut("/votes/{id:guid}/ballot", async (Guid id, BallotRequest req, ToniDb db, HttpContext http, PushService push) =>
        {
            if (req.Choice is not ("ja" or "nein")) return Http.Error("Stimme muss \"ja\" oder \"nein\" sein.");
            if (CurrentUser.Get(http).PersonId is not { } me)
                return Http.Error("Dieser Zugang ist keiner Person zugeordnet und kann nicht abstimmen.", StatusCodes.Status403Forbidden);
            var vote = await db.Votes.Include(v => v.Ballots).FirstOrDefaultAsync(v => v.Id == id);
            if (vote is null) return Http.NotFound("Abstimmung");
            if (vote.Status != VoteStatus.Offen) return Http.Error("Die Abstimmung ist bereits ausgewertet.", StatusCodes.Status409Conflict);
            var now = DateTimeOffset.UtcNow;
            if (vote.EndsAt <= now) return Http.Error("Die Abstimmung ist abgelaufen.", StatusCodes.Status409Conflict);
            var ballot = vote.Ballots.FirstOrDefault(b => b.PersonId == me);
            if (ballot is null) vote.Ballots.Add(new Ballot { PersonId = me, Choice = req.Choice });
            else ballot.Choice = req.Choice;
            var closed = VoteRules.IsDecided(vote, await VoteRules.VotersAsync(db));
            if (closed) VoteRules.Close(db, vote, now);
            await db.SaveChangesAsync();
            if (closed) await push.VoteClosedAsync(db, vote);
            return Results.Ok(VoteDto.From(vote));
        });

        var me = api.MapGroup("/me");

        me.MapPut("/color", async (ColorRequest req, ToniDb db, HttpContext http) =>
        {
            if (!Palette.IsHexColor(req.Color)) return Http.Error("Ungültige Farbe.");
            if (await MyPerson(db, http) is not { } person) return NoPerson();
            person.Color = req.Color.ToLowerInvariant();
            await db.SaveChangesAsync();
            return Results.Ok(PersonDto.From(person));
        });

        me.MapPut("/avatar", async (AvatarRequest req, ToniDb db, HttpContext http) =>
        {
            if (req.Avatar is { } a && (a.Length > MaxAvatarLength || !a.StartsWith("data:image/", StringComparison.Ordinal)))
                return Http.Error("Ungültiges Profilbild.");
            if (await MyPerson(db, http) is not { } person) return NoPerson();
            person.Avatar = req.Avatar;
            await db.SaveChangesAsync();
            return Results.Ok(PersonDto.From(person));
        });

        // ---- Push (Web Push of the PWA) ----
        me.MapPut("/push", async (PushDeviceRequest req, ToniDb db, HttpContext http) =>
        {
            if (!Uri.TryCreate(req.Endpoint, UriKind.Absolute, out var url) || url.Scheme != "https" || req.Endpoint.Length > 1000
                || string.IsNullOrEmpty(req.P256dh) || req.P256dh.Length > 200 || string.IsNullOrEmpty(req.Auth) || req.Auth.Length > 100)
                return Http.Error("Ungültiges Push-Abo.");
            var userId = CurrentUser.Get(http).Id;
            // One browser belongs to whoever logged in on it last.
            var device = await db.PushDevices.FirstOrDefaultAsync(d => d.Endpoint == req.Endpoint);
            if (device is null) db.PushDevices.Add(new PushDevice { UserId = userId, Endpoint = req.Endpoint, P256dh = req.P256dh, Auth = req.Auth });
            else (device.UserId, device.P256dh, device.Auth) = (userId, req.P256dh, req.Auth);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });

        me.MapPost("/push/remove", async (PushEndpointRequest req, ToniDb db, HttpContext http) =>
        {
            var userId = CurrentUser.Get(http).Id;
            await db.PushDevices.Where(d => d.Endpoint == req.Endpoint && d.UserId == userId).ExecuteDeleteAsync();
            return Results.NoContent();
        });

        me.MapGet("/push", (HttpContext http) =>
            new PushSettingsDto(PushService.ParseMuted(CurrentUser.Get(http).MutedPush), PushKind.All));

        me.MapPut("/push/muted", async (PushMutedRequest req, ToniDb db, HttpContext http) =>
        {
            if (req.Muted.Any(k => !PushKind.All.Contains(k))) return Http.Error("Unbekannte Benachrichtigung.");
            var user = await db.Users.FirstAsync(u => u.Id == CurrentUser.Get(http).Id);
            user.MutedPush = string.Join(',', req.Muted.Distinct());
            await db.SaveChangesAsync();
            return Results.Ok(new PushSettingsDto(PushService.ParseMuted(user.MutedPush), PushKind.All));
        });

        me.MapPut("/password", async (PasswordRequest req, ToniDb db, HttpContext http, IPasswordHasher<User> hasher) =>
        {
            if ((req.Password ?? "").Length < 2) return Http.Error("Passwort ist zu kurz.");
            var user = await db.Users.FirstAsync(u => u.Id == CurrentUser.Get(http).Id);
            user.PasswordHash = hasher.HashPassword(user, req.Password!);
            await db.SaveChangesAsync();
            return Results.NoContent();
        });
    }

    const string CountError = "Es gibt nur einen einfachen oder doppelten Strich.";

    static int? StrikeCount(StrikeRequest req) => req.Count switch { null or 1 => 1, 2 => 2, _ => null };

    static async Task<Person?> MyPerson(ToniDb db, HttpContext http) =>
        CurrentUser.Get(http).PersonId is { } id ? await db.People.FirstOrDefaultAsync(p => p.Id == id) : null;

    static IResult NoPerson() =>
        Http.Error("Dieser Zugang ist keiner Person zugeordnet — Farbe und Bild kann nur eine zugeordnete Person setzen.",
            StatusCodes.Status403Forbidden);
}
