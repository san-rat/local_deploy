using System.Net;
using System.Net.Http.Json;
using System.Text.RegularExpressions;
using Npgsql;
using Xunit;

[Collection("Integration")]
public sealed class TaskApiTests
{
    private readonly IntegrationFixture fixture;

    public TaskApiTests(IntegrationFixture fixture)
    {
        this.fixture = fixture;
    }

    [Fact]
    public async Task TaskCrudRoundTrip_SucceedsWhenActivityServiceIsUnavailable()
    {
        await fixture.ResetTasksAsync();

        var create = await fixture.Client.PostAsJsonAsync("/api/tasks", new
        {
            title = "Round trip task",
            description = "Created by integration test",
            status = "Pending",
            priority = "High"
        });
        var created = await create.Content.ReadFromJsonAsync<TaskResponse>();

        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        Assert.NotNull(create.Headers.Location);
        Assert.NotNull(created);
        Assert.Equal("Round trip task", created.Title);
        Assert.Equal("High", created.Priority);

        var get = await fixture.Client.GetAsync($"/api/tasks/{created.Id}");
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);

        var list = await fixture.Client.GetFromJsonAsync<List<TaskResponse>>("/api/tasks");
        Assert.Contains(list!, task => task.Id == created.Id);

        var update = await fixture.Client.PutAsJsonAsync($"/api/tasks/{created.Id}", new { status = "Completed" });
        var updated = await update.Content.ReadFromJsonAsync<TaskResponse>();
        Assert.Equal(HttpStatusCode.OK, update.StatusCode);
        Assert.Equal("Completed", updated!.Status);

        var delete = await fixture.Client.DeleteAsync($"/api/tasks/{created.Id}");
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        var deleted = await fixture.Client.GetAsync($"/api/tasks/{created.Id}");
        Assert.Equal(HttpStatusCode.NotFound, deleted.StatusCode);
    }

    [Fact]
    public async Task MissingTaskEndpoints_ReturnNotFound()
    {
        await fixture.ResetTasksAsync();

        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.GetAsync("/api/tasks/99999")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.PutAsJsonAsync("/api/tasks/99999", new { status = "Pending" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await fixture.Client.DeleteAsync("/api/tasks/99999")).StatusCode);
    }

    [Theory]
    [InlineData("missing-title", "Title is required.")]
    [InlineData("bad-status", "Status must be one of: Pending, In Progress, Completed, Blocked.")]
    [InlineData("no-op-update", "At least one field must be provided.")]
    [InlineData("long-description", "Description must be 2000 characters or fewer.")]
    public async Task InvalidRequests_ReturnValidationDetails(string scenario, string expectedDetail)
    {
        await fixture.ResetTasksAsync();

        HttpResponseMessage response = scenario switch
        {
            "missing-title" => await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "", priority = "High" }),
            "bad-status" => await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "Bad status", status = "Done" }),
            "no-op-update" => await fixture.Client.PutAsJsonAsync("/api/tasks/1", new { }),
            "long-description" => await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "Long description", description = new string('x', 2001) }),
            _ => throw new InvalidOperationException($"Unexpected scenario: {scenario}")
        };
        var body = await response.Content.ReadFromJsonAsync<ValidationResponse>();

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Validation failed", body!.Error);
        Assert.Contains(expectedDetail, body.Details);
    }

    [Fact]
    public async Task CreatedTaskTimestamp_IsSerializedWithUtcOffset()
    {
        await fixture.ResetTasksAsync();

        var response = await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "Timestamp task" });
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Matches(new Regex("\\\"createdAt\\\":\\\"[^\\\"]+Z\\\""), body);
    }

    [Fact]
    public async Task TaskListPagination_ReturnsRequestedSliceAndTotalCount()
    {
        await fixture.ResetTasksAsync();

        for (var index = 1; index <= 5; index++)
        {
            var create = await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = $"Page task {index}" });
            Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        }

        var page = await fixture.Client.GetAsync("/api/tasks?limit=2&offset=2");
        var tasks = await page.Content.ReadFromJsonAsync<List<TaskResponse>>();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("5", page.Headers.GetValues("X-Total-Count").Single());
        Assert.Equal([3, 4], tasks!.Select(task => task.Id));
        Assert.Equal(HttpStatusCode.OK, (await fixture.Client.GetAsync("/api/tasks?limit=999")).StatusCode);
    }

    [Fact]
    public async Task TaskSummary_UsesCachedValueAfterDirectDatabaseInsert()
    {
        await fixture.ResetTasksAsync();
        var create = await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "Cached task" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var first = await fixture.Client.GetFromJsonAsync<SummaryResponse>("/api/tasks/summary");

        await using (var connection = new NpgsqlConnection(fixture.ConnectionString))
        {
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("INSERT INTO tasks (title, status) VALUES ('Direct task', 'Pending');", connection);
            await command.ExecuteNonQueryAsync();
        }

        var second = await fixture.Client.GetFromJsonAsync<SummaryResponse>("/api/tasks/summary");
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task TaskSummary_FallsBackToDatabaseWhenRedisStops()
    {
        await fixture.ResetTasksAsync();
        var create = await fixture.Client.PostAsJsonAsync("/api/tasks", new { title = "Fallback task" });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        await fixture.Redis.StopAsync();

        try
        {
            var response = await fixture.Client.GetAsync("/api/tasks/summary");
            var summary = await response.Content.ReadFromJsonAsync<SummaryResponse>();

            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal(1, summary!.Total);
        }
        finally
        {
            await fixture.Redis.StartAsync();
        }
    }

    [Fact]
    public async Task DatabaseRejectsInvalidStatusConstraint()
    {
        await fixture.ResetTasksAsync();
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("INSERT INTO tasks (title, status) VALUES ('x', 'Nonsense');", connection);

        await Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());
    }

    private sealed record TaskResponse(int Id, string Title, string Description, string Status, string Priority);
    private sealed record ValidationResponse(string Error, List<string> Details);
    private sealed record SummaryResponse(int Total, int Pending, int InProgress, int Completed, int Blocked);
}
