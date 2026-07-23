using System.Text.Json;
using System.Net.Http.Json;
using Microsoft.OpenApi.Models;
using Npgsql;
using Prometheus;
using StackExchange.Redis;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddEndpointsApiExplorer();
builder.Services.AddSwaggerGen(options =>
{
    options.SwaggerDoc("v1", new OpenApiInfo
    {
        Title = "LocalDeploy Lab API",
        Version = "v1",
        Description = "Task management API for the Dockerized LocalDeploy Lab home lab."
    });
});
builder.Services.AddCors(options =>
{
    options.AddPolicy("LocalFrontend", policy =>
    {
        policy
            .WithOrigins("http://localhost:5173", "http://127.0.0.1:5173")
            .AllowAnyHeader()
            .AllowAnyMethod();
    });
});

var app = builder.Build();

var swaggerEnabled = app.Environment.IsDevelopment()
    || string.Equals(
        Environment.GetEnvironmentVariable("ENABLE_SWAGGER"),
        "true",
        StringComparison.OrdinalIgnoreCase
    );

if (swaggerEnabled)
{
    app.UseSwagger();
    app.UseSwaggerUI(options =>
    {
        options.RoutePrefix = "swagger";
        options.SwaggerEndpoint("/swagger/v1/swagger.json", "LocalDeploy Lab API v1");
    });
}

app.UseCors("LocalFrontend");
app.UseHttpMetrics(options =>
{
    options.ReduceStatusCodeCardinality();
});

var logger = app.Logger;
var redisCache = new RedisCacheConnection(GetRedisConfiguration());
var activityClient = new HttpClient
{
    Timeout = TimeSpan.FromSeconds(2)
};
var activityServiceUrl = GetActivityServiceUrl();
var dependencyUp = Metrics.CreateGauge(
    "localdeploy_dependency_up",
    "Whether a LocalDeploy dependency is reachable from the app service.",
    new GaugeConfiguration
    {
        LabelNames = new[] { "service" }
    }
);
var taskSummaryCacheEvents = Metrics.CreateCounter(
    "localdeploy_task_summary_cache_events_total",
    "Task summary cache events by result.",
    new CounterConfiguration
    {
        LabelNames = new[] { "result" }
    }
);
var activityDeliveryEvents = Metrics.CreateCounter(
    "localdeploy_activity_delivery_total",
    "Best-effort activity delivery attempts by result.",
    new CounterConfiguration
    {
        LabelNames = new[] { "result" }
    }
);
const string TaskSummaryCacheKey = "tasks:summary";

dependencyUp.WithLabels("postgres").Set(0);
dependencyUp.WithLabels("redis").Set(0);

string GetConnectionString()
{
    var host = Environment.GetEnvironmentVariable("DB_HOST") ?? "localhost";
    var port = Environment.GetEnvironmentVariable("DB_PORT") ?? "5432";
    var database = Environment.GetEnvironmentVariable("DB_NAME") ?? "localdeploydb";
    var username = Environment.GetEnvironmentVariable("DB_USER") ?? "localdeploy_user";
    var password = Environment.GetEnvironmentVariable("DB_PASSWORD") ?? "localdeploy_password";

    return $"Host={host};Port={port};Database={database};Username={username};Password={password};GSS Encryption Mode=Disable";
}

string GetActivityServiceUrl()
{
    var url = Environment.GetEnvironmentVariable("ACTIVITY_SERVICE_URL") ?? "http://activity-service:8081";
    return url.TrimEnd('/');
}

ConfigurationOptions GetRedisConfiguration()
{
    var host = Environment.GetEnvironmentVariable("REDIS_HOST") ?? "localhost";
    var port = Environment.GetEnvironmentVariable("REDIS_PORT") ?? "6379";

    return new ConfigurationOptions
    {
        EndPoints = { $"{host}:{port}" },
        AbortOnConnectFail = false,
        ConnectRetry = 3,
        ConnectTimeout = 1000,
        SyncTimeout = 1000
    };
}

int GetRedisCacheSeconds()
{
    var rawValue = Environment.GetEnvironmentVariable("REDIS_CACHE_SECONDS");

    if (int.TryParse(rawValue, out var seconds) && seconds > 0)
    {
        return seconds;
    }

    return 60;
}

TaskItem ReadTask(NpgsqlDataReader reader)
{
    return new TaskItem(
        reader.GetInt32(reader.GetOrdinal("id")),
        reader.GetString(reader.GetOrdinal("title")),
        reader.IsDBNull(reader.GetOrdinal("description")) ? "" : reader.GetString(reader.GetOrdinal("description")),
        reader.GetString(reader.GetOrdinal("status")),
        reader.GetString(reader.GetOrdinal("priority")),
        reader.GetDateTime(reader.GetOrdinal("created_at")),
        reader.GetDateTime(reader.GetOrdinal("updated_at"))
    );
}

IResult ValidationError(string endpointName, IReadOnlyList<string> details)
{
    logger.LogWarning(
        "Validation failed for {EndpointName}: {ValidationDetails}",
        endpointName,
        string.Join("; ", details)
    );

    return Results.BadRequest(new ValidationErrorResponse("Validation failed", details));
}

async Task SendActivityEventAsync(string eventType, int taskId, string taskTitle, string message)
{
    try
    {
        var response = await activityClient.PostAsJsonAsync(
            $"{activityServiceUrl}/internal/activity",
            new ActivityEventRequest(eventType, taskId, taskTitle, message)
        );

        if (response.IsSuccessStatusCode)
        {
            activityDeliveryEvents.WithLabels("success").Inc();
            logger.LogInformation(
                "Activity event delivered. Event type {ActivityEventType}, Task ID {TaskId}",
                eventType,
                taskId
            );
            return;
        }

        activityDeliveryEvents.WithLabels("failure").Inc();
        logger.LogWarning(
            "Activity event delivery failed. Event type {ActivityEventType}, Task ID {TaskId}, Status code {StatusCode}",
            eventType,
            taskId,
            (int)response.StatusCode
        );
    }
    catch (Exception exception)
    {
        activityDeliveryEvents.WithLabels("failure").Inc();
        logger.LogWarning(
            "Activity event delivery failed. Event type {ActivityEventType}, Task ID {TaskId}: {ActivityError}",
            eventType,
            taskId,
            exception.Message
        );
    }
}

async Task<TaskSummaryResponse> ReadTaskSummaryFromDatabaseAsync()
{
    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using var command = new NpgsqlCommand(
        """
        SELECT
            COUNT(*)::integer AS total,
            COUNT(*) FILTER (WHERE status = 'Pending')::integer AS pending,
            COUNT(*) FILTER (WHERE status = 'In Progress')::integer AS in_progress,
            COUNT(*) FILTER (WHERE status = 'Completed')::integer AS completed,
            COUNT(*) FILTER (WHERE status = 'Blocked')::integer AS blocked
        FROM tasks;
        """,
        connection
    );

    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();

    return new TaskSummaryResponse(
        reader.GetInt32(reader.GetOrdinal("total")),
        reader.GetInt32(reader.GetOrdinal("pending")),
        reader.GetInt32(reader.GetOrdinal("in_progress")),
        reader.GetInt32(reader.GetOrdinal("completed")),
        reader.GetInt32(reader.GetOrdinal("blocked"))
    );
}

async Task<TaskSummaryResponse> GetTaskSummaryAsync()
{
    try
    {
        if (!redisCache.IsConnected)
        {
            taskSummaryCacheEvents.WithLabels("fallback").Inc();
            logger.LogWarning("Task summary cache unavailable. Redis is disconnected. Reading summary from PostgreSQL");
            return await ReadTaskSummaryFromDatabaseAsync();
        }

        var database = redisCache.GetDatabase();
        var cachedSummary = await database.StringGetAsync(TaskSummaryCacheKey);

        if (cachedSummary.HasValue)
        {
            var summary = JsonSerializer.Deserialize<TaskSummaryResponse>(cachedSummary!);

            if (summary is not null)
            {
                taskSummaryCacheEvents.WithLabels("hit").Inc();
                logger.LogInformation("Task summary cache hit");
                return summary;
            }

            logger.LogWarning("Task summary cache value could not be deserialized");
        }

        logger.LogInformation("Task summary cache miss");
        taskSummaryCacheEvents.WithLabels("miss").Inc();

        var freshSummary = await ReadTaskSummaryFromDatabaseAsync();

        await database.StringSetAsync(
            TaskSummaryCacheKey,
            JsonSerializer.Serialize(freshSummary),
            TimeSpan.FromSeconds(GetRedisCacheSeconds())
        );

        logger.LogInformation("Task summary cached for {CacheSeconds} seconds", GetRedisCacheSeconds());

        return freshSummary;
    }
    catch (Exception exception)
    {
        taskSummaryCacheEvents.WithLabels("fallback").Inc();
        logger.LogWarning(
            "Task summary cache unavailable. Reading summary from PostgreSQL: {RedisError}",
            exception.Message
        );
        return await ReadTaskSummaryFromDatabaseAsync();
    }
}

async Task InvalidateTaskSummaryCacheAsync()
{
    try
    {
        var database = redisCache.GetDatabase();
        await database.KeyDeleteAsync(TaskSummaryCacheKey);
        logger.LogInformation("Task summary cache invalidated");
    }
    catch (Exception exception)
    {
        logger.LogWarning("Task summary cache invalidation failed: {RedisError}", exception.Message);
    }
}

string GetRedisStatus()
{
    try
    {
        var isConnected = redisCache.IsConnected;
        dependencyUp.WithLabels("redis").Set(isConnected ? 1 : 0);

        return isConnected ? "connected" : "disconnected";
    }
    catch (Exception exception)
    {
        dependencyUp.WithLabels("redis").Set(0);
        logger.LogWarning("Redis health check failed: {RedisError}", exception.Message);
        return "disconnected";
    }
}

app.MapGet("/health", async () =>
{
    var databaseStatus = "connected";
    var redisStatus = GetRedisStatus();

    try
    {
        await using var connection = new NpgsqlConnection(GetConnectionString());
        await connection.OpenAsync();
        dependencyUp.WithLabels("postgres").Set(1);
    }
    catch (Exception exception)
    {
        databaseStatus = "disconnected";
        dependencyUp.WithLabels("postgres").Set(0);

        logger.LogWarning(
            exception,
            "Health check requested. Database status: {DatabaseStatus}",
            "disconnected"
        );
    }

    logger.LogInformation(
        "Health check requested. Database status: {DatabaseStatus}, Redis status: {RedisStatus}",
        databaseStatus,
        redisStatus
    );

    return Results.Ok(new
    {
        status = "running",
        service = "localdeploy-api",
        database = databaseStatus,
        redis = redisStatus
    });
})
.WithName("GetHealth")
.WithTags("Health")
.WithOpenApi(operation =>
{
    operation.Summary = "Check API, database, and Redis health";
    operation.Description = "Returns API status and whether the backend can connect to PostgreSQL and Redis.";
    return operation;
});

app.MapMetrics("/metrics");

app.MapGet("/api/tasks", async (int? limit, int? offset, HttpResponse response) =>
{
    var pageSize = Math.Clamp(limit ?? 50, 1, 200);
    var skip = Math.Max(offset ?? 0, 0);
    var tasks = new List<TaskItem>();

    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using (var countCommand = new NpgsqlCommand("SELECT COUNT(*)::integer FROM tasks;", connection))
    {
        var total = (int)(await countCommand.ExecuteScalarAsync())!;
        response.Headers["X-Total-Count"] = total.ToString();
    }

    await using var command = new NpgsqlCommand(
        """
        SELECT id, title, description, status, priority, created_at, updated_at
        FROM tasks
        ORDER BY id
        LIMIT @limit OFFSET @offset;
        """,
        connection
    );

    command.Parameters.AddWithValue("limit", pageSize);
    command.Parameters.AddWithValue("offset", skip);

    await using var reader = await command.ExecuteReaderAsync();

    while (await reader.ReadAsync())
    {
        tasks.Add(ReadTask(reader));
    }

    logger.LogInformation("Task list requested. Returned {TaskCount} tasks", tasks.Count);

    return Results.Ok(tasks);
})
.WithName("GetTasks")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "List tasks";
    operation.Description = "Returns tasks ordered by ID with limit/offset pagination (default 50, maximum 200).";
    return operation;
});

app.MapGet("/api/tasks/summary", async () =>
{
    var summary = await GetTaskSummaryAsync();

    logger.LogInformation(
        "Task summary requested. Total {TotalTasks}, Pending {PendingTasks}, In Progress {InProgressTasks}, Completed {CompletedTasks}, Blocked {BlockedTasks}",
        summary.Total,
        summary.Pending,
        summary.InProgress,
        summary.Completed,
        summary.Blocked
    );

    return Results.Ok(summary);
})
.WithName("GetTaskSummary")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "Get task summary";
    operation.Description = "Returns cached task status counts. Falls back to PostgreSQL if Redis is unavailable.";
    return operation;
});

app.MapGet("/api/tasks/{id:int}", async (int id) =>
{
    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using var command = new NpgsqlCommand(
        """
        SELECT id, title, description, status, priority, created_at, updated_at
        FROM tasks
        WHERE id = @id;
        """,
        connection
    );

    command.Parameters.AddWithValue("id", id);

    await using var reader = await command.ExecuteReaderAsync();

    if (!await reader.ReadAsync())
    {
        logger.LogWarning("Task requested. Task ID {TaskId} was not found", id);

        return Results.NotFound();
    }

    var task = ReadTask(reader);

    logger.LogInformation("Task requested. Task ID {TaskId} was found", id);

    return Results.Ok(task);
})
.WithName("GetTaskById")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "Get one task";
    operation.Description = "Returns a single task by ID, or 404 if it does not exist.";
    return operation;
});

app.MapPost("/api/tasks", async (CreateTaskRequest request) =>
{
    var validationErrors = TaskValidation.ValidateCreate(request.Title, request.Description, request.Status, request.Priority);

    if (validationErrors.Count > 0)
    {
        return ValidationError("CreateTask", validationErrors);
    }

    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using var command = new NpgsqlCommand(
        """
        INSERT INTO tasks (title, description, status, priority)
        VALUES (@title, @description, @status, @priority)
        RETURNING id, title, description, status, priority, created_at, updated_at;
        """,
        connection
    );

    command.Parameters.AddWithValue("title", request.Title.Trim());
    command.Parameters.AddWithValue("description", request.Description?.Trim() ?? "");
    command.Parameters.AddWithValue("status", request.Status?.Trim() ?? "Pending");
    command.Parameters.AddWithValue("priority", request.Priority?.Trim() ?? "Medium");

    await using var reader = await command.ExecuteReaderAsync();
    await reader.ReadAsync();

    var task = ReadTask(reader);

    logger.LogInformation(
        "Task created. Task ID {TaskId}, Status {TaskStatus}, Priority {TaskPriority}",
        task.Id,
        task.Status,
        task.Priority
    );

    await InvalidateTaskSummaryCacheAsync();
    await SendActivityEventAsync(
        "task-created",
        task.Id,
        task.Title,
        $"Task created: {task.Title}"
    );

    return Results.Created($"/api/tasks/{task.Id}", task);
})
.WithName("CreateTask")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "Create task";
    operation.Description = "Creates a task with a required title, optional description, and valid status/priority values.";
    return operation;
});

app.MapPut("/api/tasks/{id:int}", async (int id, UpdateTaskRequest request) =>
{
    var validationErrors = TaskValidation.ValidateUpdate(request.Title, request.Description, request.Status, request.Priority);

    if (validationErrors.Count > 0)
    {
        return ValidationError("UpdateTask", validationErrors);
    }

    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using var command = new NpgsqlCommand(
        """
        UPDATE tasks
        SET
            title = COALESCE(@title, title),
            description = COALESCE(@description, description),
            status = COALESCE(@status, status),
            priority = COALESCE(@priority, priority),
            updated_at = CURRENT_TIMESTAMP
        WHERE id = @id
        RETURNING id, title, description, status, priority, created_at, updated_at;
        """,
        connection
    );

    command.Parameters.AddWithValue("id", id);
    command.Parameters.AddWithValue("title", request.Title is null ? DBNull.Value : request.Title.Trim());
    command.Parameters.AddWithValue("description", request.Description is null ? DBNull.Value : request.Description.Trim());
    command.Parameters.AddWithValue("status", request.Status is null ? DBNull.Value : request.Status.Trim());
    command.Parameters.AddWithValue("priority", request.Priority is null ? DBNull.Value : request.Priority.Trim());

    await using var reader = await command.ExecuteReaderAsync();

    if (!await reader.ReadAsync())
    {
        logger.LogWarning("Task update requested. Task ID {TaskId} was not found", id);

        return Results.NotFound();
    }

    var task = ReadTask(reader);

    logger.LogInformation(
        "Task updated. Task ID {TaskId}, Status {TaskStatus}, Priority {TaskPriority}",
        task.Id,
        task.Status,
        task.Priority
    );

    await InvalidateTaskSummaryCacheAsync();
    await SendActivityEventAsync(
        "task-updated",
        task.Id,
        task.Title,
        $"Task updated: {task.Title}"
    );

    return Results.Ok(task);
})
.WithName("UpdateTask")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "Update task";
    operation.Description = "Updates task fields by ID after validating provided title, status, and priority values.";
    return operation;
});

app.MapDelete("/api/tasks/{id:int}", async (int id) =>
{
    await using var connection = new NpgsqlConnection(GetConnectionString());
    await connection.OpenAsync();

    await using var command = new NpgsqlCommand(
        """
        DELETE FROM tasks
        WHERE id = @id
        RETURNING id, title;
        """,
        connection
    );

    command.Parameters.AddWithValue("id", id);

    await using var reader = await command.ExecuteReaderAsync();

    if (!await reader.ReadAsync())
    {
        logger.LogWarning("Task delete requested. Task ID {TaskId} was not found", id);

        return Results.NotFound();
    }

    var deletedTaskId = reader.GetInt32(reader.GetOrdinal("id"));
    var deletedTaskTitle = reader.GetString(reader.GetOrdinal("title"));

    logger.LogInformation("Task deleted. Task ID {TaskId}", deletedTaskId);

    await InvalidateTaskSummaryCacheAsync();
    await SendActivityEventAsync(
        "task-deleted",
        deletedTaskId,
        deletedTaskTitle,
        $"Task deleted: {deletedTaskTitle}"
    );

    return Results.NoContent();
})
.WithName("DeleteTask")
.WithTags("Tasks")
.WithOpenApi(operation =>
{
    operation.Summary = "Delete task";
    operation.Description = "Deletes a task by ID, or returns 404 if the task does not exist.";
    return operation;
});

app.Run();

record TaskItem(
    int Id,
    string Title,
    string Description,
    string Status,
    string Priority,
    DateTime CreatedAt,
    DateTime UpdatedAt
);

record TaskSummaryResponse(
    int Total,
    int Pending,
    int InProgress,
    int Completed,
    int Blocked
);

record ActivityEventRequest(
    string EventType,
    int? TaskId,
    string TaskTitle,
    string Message
);

record CreateTaskRequest(
    string Title,
    string? Description,
    string? Status,
    string? Priority
);

record UpdateTaskRequest(
    string? Title,
    string? Description,
    string? Status,
    string? Priority
);

record ValidationErrorResponse(
    string Error,
    IReadOnlyList<string> Details
);

sealed class RedisCacheConnection
{
    private readonly ConfigurationOptions configuration;
    private readonly object syncRoot = new();
    private IConnectionMultiplexer? connection;

    public RedisCacheConnection(ConfigurationOptions configuration)
    {
        this.configuration = configuration;
    }

    public IDatabase GetDatabase()
    {
        return GetConnection().GetDatabase();
    }

    public bool IsConnected => GetConnection().IsConnected;

    private IConnectionMultiplexer GetConnection()
    {
        lock (syncRoot)
        {
            if (connection is null)
            {
                connection = ConnectionMultiplexer.Connect(configuration);
            }

            return connection;
        }
    }
}

public partial class Program { }
