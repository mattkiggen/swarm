using System.Text.Json;
using Swarm;

try
{
    return Commands.Run(args);
}
catch (SwarmException ex)
{
    var json = JsonSerializer.Serialize(new ErrorResponse(ex.Message, ex.Code), SwarmJsonContext.Default.ErrorResponse);
    Console.Error.WriteLine(json);
    return ex.ExitCode;
}
catch (Exception ex)
{
    var json = JsonSerializer.Serialize(new ErrorResponse(ex.Message, "internal_error"), SwarmJsonContext.Default.ErrorResponse);
    Console.Error.WriteLine(json);
    return 1;
}
