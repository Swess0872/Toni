using System.Net;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Toni.Api.Contracts;
using Toni.Api.Data;

namespace Toni.Api.Tests;

public class PushTests : IAsyncLifetime
{
    readonly ToniFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();
    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    async Task<StateDto> State(HttpClient c) => (await c.GetFromJsonAsync<StateDto>("/api/state"))!;

    static string Endpoint(string who) => $"https://push.example/{who}";

    /// <summary>Logs in and subscribes this "browser" for push.</summary>
    async Task<HttpClient> Subscribed(string user, string password)
    {
        var c = await _factory.LoginAsync(user, password);
        (await c.PutAsJsonAsync("/api/me/push", new PushDeviceRequest(Endpoint(user), "p256dh-key", "auth-key"))).EnsureSuccessStatusCode();
        return c;
    }

    [Fact]
    public async Task Public_key_is_offered()
    {
        var key = await _factory.CreateClient().GetFromJsonAsync<PushKeyDto>("/api/push/key");
        Assert.Equal("test-public", key!.PublicKey);
    }

    [Fact]
    public async Task New_vote_notifies_everyone_but_who_started_it()
    {
        var max = await Subscribed("max", "toni2026");
        await Subscribed("lena", "toni");
        await Subscribed("jonas", "toni");
        var state = await State(max);
        var lena = state.People.Single(p => p.Name == "Lena");

        (await max.PostAsJsonAsync("/api/votes", new StrikeRequest(lena.Id, state.Periods[0].Id, "Pizza verbrannt")))
            .EnsureSuccessStatusCode();

        var sent = await _factory.Push.WaitForAsync(2);
        Assert.Equal([Endpoint("jonas"), Endpoint("lena")], sent.Select(s => s.Endpoint).Order());
        Assert.All(sent, s => Assert.Equal("Strich für Lena?", s.Note.Title));
    }

    [Fact]
    public async Task Closing_vote_announces_result_to_all()
    {
        await Subscribed("max", "toni2026");
        await Subscribed("lena", "toni");
        var jonas = await Subscribed("jonas", "toni");
        var vote = (await State(jonas)).Votes.Single();

        // Seeded: Max ja, Sophie nein. Jonas' ja closes it.
        (await jonas.PutAsJsonAsync($"/api/votes/{vote.Id}/ballot", new BallotRequest("ja"))).EnsureSuccessStatusCode();

        var sent = await _factory.Push.WaitForAsync(3);
        Assert.Equal(3, sent.Count);
        Assert.All(sent, s => Assert.StartsWith("Strich für", s.Note.Title));
        Assert.All(sent, s => Assert.Contains("Ja 2 : 1 Nein", s.Note.Body));
    }

    [Fact]
    public async Task Muted_kind_is_not_sent()
    {
        var lena = await Subscribed("lena", "toni");
        var settings = await (await lena.PutAsJsonAsync("/api/me/push/muted", new PushMutedRequest(["strich"])))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<PushSettingsDto>();
        Assert.Equal(["strich"], settings!.Muted);

        var state = await State(lena);
        var me = state.People.Single(p => p.Name == "Lena");
        (await lena.PostAsJsonAsync("/api/strikes", new StrikeRequest(me.Id, state.Periods[0].Id, "Selber schuld"))).EnsureSuccessStatusCode();

        Assert.Empty(await _factory.Push.WaitForAsync(1));
        var bad = await lena.PutAsJsonAsync("/api/me/push/muted", new PushMutedRequest(["spam"]));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    [Fact]
    public async Task Direct_strike_notifies_only_the_person()
    {
        var max = await Subscribed("max", "toni2026");
        await Subscribed("lena", "toni");
        var state = await State(max);
        var lena = state.People.Single(p => p.Name == "Lena");

        (await max.PostAsJsonAsync("/api/strikes", new StrikeRequest(lena.Id, state.Periods[0].Id, "Zu spät", 2))).EnsureSuccessStatusCode();

        var sent = Assert.Single(await _factory.Push.WaitForAsync(1));
        Assert.Equal(Endpoint("lena"), sent.Endpoint);
        Assert.Equal("Du hast einen Doppelstrich!", sent.Note.Title);
    }

    [Fact]
    public async Task Reminder_goes_once_to_those_who_have_not_voted()
    {
        await Subscribed("max", "toni2026");   // voted ja in the seed
        await Subscribed("lena", "toni");
        await Subscribed("jonas", "toni");
        var keeper = _factory.Services.GetRequiredService<VoteKeeper>();
        var vote = (await State(_factory.CreateClient())).Votes.Single();
        var soon = vote.EndsAt - TimeSpan.FromMinutes(10);

        Assert.Equal(0, await keeper.RemindAsync(vote.EndsAt - TimeSpan.FromHours(1)));
        Assert.Equal(1, await keeper.RemindAsync(soon));
        Assert.Equal(0, await keeper.RemindAsync(soon));

        var sent = await _factory.Push.WaitForAsync(2);
        Assert.Equal([Endpoint("jonas"), Endpoint("lena")], sent.Select(s => s.Endpoint).Order());
    }

    [Fact]
    public async Task Unsubscribed_browser_is_forgotten()
    {
        var max = await Subscribed("max", "toni2026");
        await Subscribed("lena", "toni");
        _factory.Push.Gone.Add(Endpoint("lena"));
        var state = await State(max);
        var lena = state.People.Single(p => p.Name == "Lena");

        (await max.PostAsJsonAsync("/api/strikes", new StrikeRequest(lena.Id, state.Periods[0].Id, "Weg"))).EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ToniDb>();
        for (var i = 0; i < 100 && await db.PushDevices.AnyAsync(d => d.Endpoint == Endpoint("lena")); i++) await Task.Delay(20);
        Assert.False(await db.PushDevices.AnyAsync(d => d.Endpoint == Endpoint("lena")));
    }

    [Fact]
    public async Task Logout_removes_the_browser()
    {
        var lena = await Subscribed("lena", "toni");
        (await lena.PostAsJsonAsync("/api/me/push/remove", new PushEndpointRequest(Endpoint("lena")))).EnsureSuccessStatusCode();

        using var scope = _factory.Services.CreateScope();
        Assert.False(await scope.ServiceProvider.GetRequiredService<ToniDb>().PushDevices.AnyAsync());
    }

    [Fact]
    public async Task Last_month_winner_is_announced_with_the_new_month()
    {
        await Subscribed("lena", "toni");
        var keeper = _factory.Services.GetRequiredService<MonthKeeper>();
        var today = DateOnly.FromDateTime(DateTime.Now);
        var next = today.AddMonths(1);

        Assert.True(await keeper.EnsureCurrentMonthAsync(new DateOnly(next.Year, next.Month, 1)));

        var sent = Assert.Single(await _factory.Push.WaitForAsync(1));
        Assert.StartsWith("Toni ", sent.Note.Title);
    }
}
