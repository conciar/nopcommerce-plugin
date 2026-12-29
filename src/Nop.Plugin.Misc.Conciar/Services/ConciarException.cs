using System.Text.Json;

namespace Nop.Plugin.Misc.Conciar.Services;

/// <summary>Conciar said no, or said nothing.</summary>
public class ConciarException(string message, int status, string code, JsonElement? data = null) : Exception(message)
{
    /// <summary>The HTTP status, 0 when Conciar could not be reached.</summary>
    public int Status { get; } = status;

    public string Code { get; } = code;

    public JsonElement? Answer { get; } = data;

    /// <summary>Trying again later can help, without anybody changing anything.</summary>
    public bool Temporary => Status is 0 or 401 or 402 or 403 or 408 or 429 or >= 500;
}
