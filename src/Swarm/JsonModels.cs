using System.Text.Json;
using System.Text.Json.Serialization;

namespace Swarm;

public sealed record ErrorResponse(string Error, string Code);

public sealed record InitResponse(
    bool Ok,
    string Db,
    string JournalMode,
    string? Skill,
    string SkillAction);

public sealed record SeedTaskInput(string? Title, JsonElement? Payload, int? MaxAttempts);

public sealed record SeedResponse(bool Ok, int Seeded, List<long> TaskIds);

public sealed record TaskRecord(
    long Id,
    string Title,
    JsonElement Payload,
    string Status,
    string? WorkerId,
    int Attempts,
    int MaxAttempts,
    string? ResultSummary,
    string? ErrorMessage,
    long CreatedAt,
    long? ClaimedAt,
    long? HeartbeatAt,
    long? CompletedAt);

public sealed record ClaimResponse(TaskRecord? Task);

public sealed record HeartbeatResponse(bool Ok, string WorkerId, long TaskId, long HeartbeatAt);

public sealed record DoneResponse(bool Ok, long TaskId, string WorkerId, string Status, string ResultSummary);

public sealed record FailResponse(
    bool Ok,
    long TaskId,
    string WorkerId,
    string Status,
    bool Requeued,
    int Attempts,
    int MaxAttempts,
    string ErrorMessage);

public sealed record ReapResponse(
    bool Ok,
    int TimeoutSeconds,
    int Reaped,
    int Requeued,
    int Failed,
    List<long> TaskIds);

public sealed record StatusCounts(int Pending, int Claimed, int Done, int Failed, int Total);

public sealed record WorkerStatusRecord(
    string WorkerId,
    long? Pid,
    string Status,
    long? CurrentTaskId,
    long LastHeartbeat,
    long HeartbeatAgeSeconds);

public sealed record StatusResponse(
    string Db,
    StatusCounts Counts,
    double ProgressPercent,
    List<WorkerStatusRecord> Workers,
    List<TaskRecord> RecentTasks);

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    WriteIndented = false)]
[JsonSerializable(typeof(ErrorResponse))]
[JsonSerializable(typeof(InitResponse))]
[JsonSerializable(typeof(SeedTaskInput))]
[JsonSerializable(typeof(List<SeedTaskInput>))]
[JsonSerializable(typeof(SeedResponse))]
[JsonSerializable(typeof(TaskRecord))]
[JsonSerializable(typeof(List<TaskRecord>))]
[JsonSerializable(typeof(ClaimResponse))]
[JsonSerializable(typeof(HeartbeatResponse))]
[JsonSerializable(typeof(DoneResponse))]
[JsonSerializable(typeof(FailResponse))]
[JsonSerializable(typeof(ReapResponse))]
[JsonSerializable(typeof(StatusCounts))]
[JsonSerializable(typeof(WorkerStatusRecord))]
[JsonSerializable(typeof(List<WorkerStatusRecord>))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(string))]
internal sealed partial class SwarmJsonContext : JsonSerializerContext;

internal static class JsonHelpers
{
    public static JsonElement ParsePayload(string payloadJson)
    {
        var input = string.IsNullOrWhiteSpace(payloadJson) ? "{}" : payloadJson;
        try
        {
            using var doc = JsonDocument.Parse(input);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return JsonSerializer.SerializeToElement(input, SwarmJsonContext.Default.String);
        }
    }
}
