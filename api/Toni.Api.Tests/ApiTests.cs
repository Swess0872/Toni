using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.DependencyInjection;
using Toni.Api.Contracts;
using Toni.Api.Data;

namespace Toni.Api.Tests;

public class ApiTests : IAsyncLifetime
{
    readonly ToniFactory _factory = new();

    public Task InitializeAsync() => _factory.InitializeAsync();
    public Task DisposeAsync() { _factory.Dispose(); return Task.CompletedTask; }

    async Task<StateDto> State(HttpClient c) => (await c.GetFromJsonAsync<StateDto>("/api/state"))!;

    [Fact]
    public async Task State_is_public_and_contains_demo_data()
    {
        var state = await State(_factory.CreateClient());
        Assert.Equal(6, state.People.Count);
        Assert.Single(state.Votes);
        Assert.NotEmpty(state.Strikes);
    }

    [Fact]
    public async Task Wrong_password_is_rejected()
    {
        var res = await _factory.CreateClient().PostAsJsonAsync("/api/auth/login", new LoginRequest("max", "falsch"));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Logged_out_users_cannot_add_strikes()
    {
        var client = _factory.CreateClient();
        var state = await State(client);
        var res = await client.PostAsJsonAsync("/api/strikes", new StrikeRequest(state.People[0].Id, state.Periods[0].Id, "Test-Strich"));
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
    }

    [Fact]
    public async Task Member_adds_strike_but_cannot_use_admin_endpoints()
    {
        var lena = await _factory.LoginAsync("lena", "toni");
        var state = await State(lena);
        var before = state.Strikes.Count;

        var add = await lena.PostAsJsonAsync("/api/strikes", new StrikeRequest(state.People[2].Id, state.Periods[0].Id, "Abwasch vergessen"));
        add.EnsureSuccessStatusCode();
        Assert.Equal(before + 1, (await State(lena)).Strikes.Count);

        var admin = await lena.PostAsJsonAsync("/api/people", new PersonCreateRequest("Eve"));
        Assert.Equal(HttpStatusCode.Forbidden, admin.StatusCode);
    }

    [Fact]
    public async Task Accepted_vote_creates_strike_from_vote()
    {
        var max = await _factory.LoginAsync("max", "toni2026");
        var vote = (await State(max)).Votes.Single();

        // Seeded ballots: Max ja, Sophie nein. Jonas' ja tips it, and his ballot
        // closes the vote without anybody evaluating it.
        var jonas = await _factory.LoginAsync("jonas", "toni");
        var res = await jonas.PutAsJsonAsync($"/api/votes/{vote.Id}/ballot", new BallotRequest("ja"));
        var resolved = await res.EnsureSuccessStatusCode().Content.ReadFromJsonAsync<VoteDto>();

        Assert.Equal("angenommen", resolved!.Status);
        var state = await State(max);
        Assert.Empty(state.Votes);
        // The strike remembers who proposed the vote.
        Assert.Contains(state.Strikes, s => s.Source == "abstimmung" && s.PersonId == vote.PersonId && s.Reason == vote.Reason
            && s.CreatedBy == vote.CreatedBy && s.CreatedBy != null);

        // Evaluated votes stay visible with who voted what.
        var history = await _factory.CreateClient().GetFromJsonAsync<List<VoteDto>>("/api/votes/history");
        var past = history!.Single(v => v.Id == vote.Id);
        Assert.Equal("angenommen", past.Status);
        Assert.Equal(3, past.Ballots.Count);
    }

    [Fact]
    public async Task State_tells_who_can_vote_and_after_how_many_ballots()
    {
        var state = await State(_factory.CreateClient());
        Assert.Equal(3, state.Voters.Count);
        Assert.Equal(2, state.Quorum);
        Assert.True(state.Votes.Single().EndsAt > DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task Vote_with_one_ballot_stays_open()
    {
        var lena = await _factory.LoginAsync("lena", "toni");
        var vote = (await State(lena)).Votes.Single();
        // Three can vote, at least two must: one ballot decides nothing yet.
        var fresh = await (await lena.PostAsJsonAsync("/api/votes", new StrikeRequest(vote.PersonId, vote.PeriodId, "Neu")))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<VoteDto>();
        var after = await (await lena.PutAsJsonAsync($"/api/votes/{fresh!.Id}/ballot", new BallotRequest("ja")))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<VoteDto>();

        Assert.Equal("offen", after!.Status);
        Assert.InRange(after.EndsAt - after.CreatedAt, TimeSpan.FromHours(2.9), TimeSpan.FromHours(3.1));
    }

    [Fact]
    public async Task Vote_closes_when_its_time_is_up()
    {
        var keeper = _factory.Services.GetRequiredService<VoteKeeper>();
        var vote = (await State(_factory.CreateClient())).Votes.Single();

        Assert.Equal(0, await keeper.CloseDueAsync(DateTimeOffset.UtcNow));
        Assert.Equal(1, await keeper.CloseDueAsync(vote.EndsAt.AddMinutes(1)));

        // The acquittal stays in the state; it is no longer open.
        Assert.Equal("abgelehnt", (await State(_factory.CreateClient())).Votes.Single(v => v.Id == vote.Id).Status);
        var history = await _factory.CreateClient().GetFromJsonAsync<List<VoteDto>>("/api/votes/history");
        Assert.Equal("abgelehnt", history!.Single(v => v.Id == vote.Id).Status); // 1:1 is no majority for a strike
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 2)]
    [InlineData(6, 2)]
    [InlineData(7, 3)]
    [InlineData(9, 3)]
    [InlineData(12, 4)]
    public void Quorum_is_a_third_but_at_least_two(int voters, int quorum) =>
        Assert.Equal(quorum, VoteRules.Quorum(voters));

    [Fact]
    public async Task Only_admins_close_a_vote_early()
    {
        var lena = await _factory.LoginAsync("lena", "toni");
        var vote = (await State(lena)).Votes.Single();
        Assert.Equal(HttpStatusCode.Forbidden, (await lena.PostAsync($"/api/votes/{vote.Id}/resolve", null)).StatusCode);
    }

    [Fact]
    public async Task Double_strike_adds_two()
    {
        var lena = await _factory.LoginAsync("lena", "toni");
        var state = await State(lena);
        var person = state.People[2].Id;
        var before = state.Strikes.Count(s => s.PersonId == person);

        (await lena.PostAsJsonAsync("/api/strikes", new StrikeRequest(person, state.Periods[0].Id, "Doppelt gemoppelt", 2)))
            .EnsureSuccessStatusCode();
        var after = await State(lena);
        Assert.Equal(before + 2, after.Strikes.Count(s => s.PersonId == person));
        // Both remember who entered them.
        var lenaId = after.People.Single(p => p.Name == "Lena").Id;
        Assert.All(after.Strikes.Where(s => s.Reason == "Doppelt gemoppelt"), s => Assert.Equal(lenaId, s.CreatedBy));

        var three = await lena.PostAsJsonAsync("/api/strikes", new StrikeRequest(person, state.Periods[0].Id, "Zu viel", 3));
        Assert.Equal(HttpStatusCode.BadRequest, three.StatusCode);
    }

    [Fact]
    public async Task Accepted_double_vote_adds_two_strikes()
    {
        var lena = await _factory.LoginAsync("lena", "toni");
        var jonas = await _factory.LoginAsync("jonas", "toni");
        var state = await State(lena);
        var person = state.People[3].Id;
        var vote = await (await lena.PostAsJsonAsync("/api/votes", new StrikeRequest(person, state.Periods[0].Id, "Doppelt", 2)))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<VoteDto>();
        Assert.Equal(2, vote!.Count);

        (await lena.PutAsJsonAsync($"/api/votes/{vote.Id}/ballot", new BallotRequest("ja"))).EnsureSuccessStatusCode();
        var closed = await (await jonas.PutAsJsonAsync($"/api/votes/{vote.Id}/ballot", new BallotRequest("ja")))
            .EnsureSuccessStatusCode().Content.ReadFromJsonAsync<VoteDto>();

        Assert.Equal("angenommen", closed!.Status);
        Assert.Equal(2, (await State(lena)).Strikes.Count(s => s.PersonId == person && s.Reason == "Doppelt"));
    }

    [Fact]
    public async Task Missing_month_is_created_once()
    {
        var keeper = _factory.Services.GetRequiredService<MonthKeeper>();
        var day = new DateOnly(2099, 3, 15);

        Assert.True(await keeper.EnsureCurrentMonthAsync(day));
        Assert.False(await keeper.EnsureCurrentMonthAsync(day));

        var months = (await State(_factory.CreateClient())).Periods.Where(p => p.Year == 2099 && p.Month == 2).ToList();
        Assert.Single(months);
        Assert.Equal(new DateOnly(2099, 3, 1), months[0].Start);
        Assert.Equal(new DateOnly(2099, 3, 31), months[0].End);
    }

    [Fact]
    public async Task Admin_closes_tied_vote_without_strike()
    {
        var max = await _factory.LoginAsync("max", "toni2026");
        var vote = (await State(max)).Votes.Single();
        var before = (await State(max)).Strikes.Count;

        var resolved = await (await max.PostAsync($"/api/votes/{vote.Id}/resolve", null)).Content.ReadFromJsonAsync<VoteDto>();

        Assert.Equal("abgelehnt", resolved!.Status);
        Assert.Equal(before, (await State(max)).Strikes.Count);
    }

    [Fact]
    public async Task Removing_a_login_ends_its_session()
    {
        var max = await _factory.LoginAsync("max", "toni2026");
        var lena = await _factory.LoginAsync("lena", "toni");
        var users = await max.GetFromJsonAsync<List<UserDto>>("/api/users");
        (await max.DeleteAsync($"/api/users/{users!.Single(u => u.Username == "lena").Id}")).EnsureSuccessStatusCode();

        Assert.Equal(HttpStatusCode.Unauthorized, (await lena.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task Last_admin_cannot_be_demoted()
    {
        var max = await _factory.LoginAsync("max", "toni2026");
        var users = await max.GetFromJsonAsync<List<UserDto>>("/api/users");
        var res = await max.PatchAsJsonAsync($"/api/users/{users!.Single(u => u.Username == "max").Id}", new UserPatchRequest(null, null, "mitglied"));
        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
    }

    [Fact]
    public async Task Deleting_a_person_removes_their_strikes_and_login()
    {
        var max = await _factory.LoginAsync("max", "toni2026");
        var jonas = (await State(max)).People.Single(p => p.Name == "Jonas");
        (await max.DeleteAsync($"/api/people/{jonas.Id}")).EnsureSuccessStatusCode();

        var state = await State(max);
        Assert.DoesNotContain(state.Strikes, s => s.PersonId == jonas.Id);
        var users = await max.GetFromJsonAsync<List<UserDto>>("/api/users");
        Assert.DoesNotContain(users!, u => u.Username == "jonas");
    }
}
