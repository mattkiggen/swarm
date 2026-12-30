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

public sealed record SeedTaskInput(
    string? Title,
    JsonElement? Payload,
    int? MaxAttempts,
    string? Key = null,
    string? Role = null,
    int? Priority = null,
    List<string>? DependsOn = null);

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
    long? CompletedAt,
    string? Key = null,
    string? Role = null,
    int Priority = 0,
    List<long>? DependsOn = null,
    bool IsBlocked = false);

public sealed record TaskEventRecord(
    long Id,
    long TaskId,
    string EventType,
    string? WorkerId,
    string? Message,
    long CreatedAt);

public sealed record AddResponse(bool Ok, TaskRecord Task);

public sealed record ShowResponse(TaskRecord Task, List<TaskEventRecord> Events);

public sealed record LogResponse(List<TaskEventRecord> Events);

public sealed record RetryResponse(bool Ok, long TaskId, string Status, int MaxAttempts);

public sealed record CancelResponse(bool Ok, long TaskId, string Status, string? Reason);

public sealed record ClaimResponse(TaskRecord? Task);

public sealed record ClaimBatchResponse(List<TaskRecord> Tasks);

public sealed record BatchRequest(
    string? Cmd,
    string? Title = null,
    JsonElement? Payload = null,
    string? Key = null,
    string? Role = null,
    int? Priority = null,
    int? MaxAttempts = null,
    List<string>? DependsOn = null,
    List<SeedTaskInput>? Tasks = null,
    string? Worker = null,
    long? Pid = null,
    long? Task = null,
    int? Count = null,
    string? Summary = null,
    string? Error = null,
    string? Reason = null,
    int? Timeout = null,
    int? ReapTimeout = null,
    bool? DeadPids = null,
    int? Limit = null);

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
    List<long> TaskIds,
    bool CheckedDeadPids = false);

public sealed record StatusCounts(
    int Pending,
    int Claimed,
    int Done,
    int Failed,
    int Total,
    int Cancelled = 0,
    int Blocked = 0);

public sealed record WorkerStatusRecord(
    string WorkerId,
    long? Pid,
    string Status,
    long? CurrentTaskId,
    long LastHeartbeat,
    long HeartbeatAgeSeconds,
    bool? PidAlive = null);

public sealed record StatusResponse(
    string Db,
    StatusCounts Counts,
    double ProgressPercent,
    List<WorkerStatusRecord> Workers,
    List<TaskRecord> RecentTasks);

public sealed record WaitResponse(
    bool Ok,
    bool Settled,
    StatusCounts Counts,
    double ProgressPercent,
    long ElapsedSeconds);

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
[JsonSerializable(typeof(TaskEventRecord))]
[JsonSerializable(typeof(List<TaskEventRecord>))]
[JsonSerializable(typeof(AddResponse))]
[JsonSerializable(typeof(ShowResponse))]
[JsonSerializable(typeof(LogResponse))]
[JsonSerializable(typeof(RetryResponse))]
[JsonSerializable(typeof(CancelResponse))]
[JsonSerializable(typeof(ClaimResponse))]
[JsonSerializable(typeof(ClaimBatchResponse))]
[JsonSerializable(typeof(BatchRequest))]
[JsonSerializable(typeof(HeartbeatResponse))]
[JsonSerializable(typeof(DoneResponse))]
[JsonSerializable(typeof(FailResponse))]
[JsonSerializable(typeof(ReapResponse))]
[JsonSerializable(typeof(StatusCounts))]
[JsonSerializable(typeof(WorkerStatusRecord))]
[JsonSerializable(typeof(List<WorkerStatusRecord>))]
[JsonSerializable(typeof(StatusResponse))]
[JsonSerializable(typeof(WaitResponse))]
[JsonSerializable(typeof(List<long>))]
[JsonSerializable(typeof(List<string>))]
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
