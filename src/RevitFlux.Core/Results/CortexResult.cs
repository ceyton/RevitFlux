using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Collections.Generic;

namespace RevitFlux.Core.Results;

public class CortexResult<T>
{
    [JsonProperty("success")]
    public bool Success { get; }

    [JsonProperty("data", NullValueHandling = NullValueHandling.Ignore)]
    public T? Data { get; }

    [JsonProperty("error", NullValueHandling = NullValueHandling.Ignore)]
    public CortexError? Error { get; }

    private CortexResult(bool success, T? data, CortexError? error)
    {
        Success = success;
        Data = data;
        Error = error;
    }

    public static CortexResult<T> Ok(T data)
        => new(true, data, null);

    /// <summary>
    /// Adds <paramref name="fields"/> to the data of a success, or to the error context of a
    /// failure. A success whose data is not a JSON object is returned unchanged.
    /// </summary>
    public static CortexResult<object> WithFields(CortexResult<object> result, JObject fields)
    {
        if (!fields.HasValues) return result;
        try
        {
            if (result.Success)
            {
                // A copy: the original may be a cached result.
                var data = (result.Data as JObject)?.DeepClone() as JObject;
                if (data == null && result.Data != null)
                {
                    if (JToken.FromObject(result.Data) is not JObject converted) return result;
                    data = converted;
                }
                data ??= new JObject();
                foreach (var p in fields.Properties()) data[p.Name] = p.Value;
                return CortexResult<object>.Ok(data);
            }

            var error = result.Error!;
            var context = error.Context != null
                ? new Dictionary<string, object>(error.Context)
                : new Dictionary<string, object>();
            foreach (var p in fields.Properties()) context[p.Name] = p.Value;
            return CortexResult<object>.Fail(error.Code, error.Message, error.Suggestion, context);
        }
        catch (System.Exception)
        {
            return result; // the extras are extra; never lose the result over them
        }
    }

    public static CortexResult<T> Fail(CortexErrorCode code, string message,
        string? suggestion = null, Dictionary<string, object>? context = null)
        => new(false, default, new CortexError(code, message, suggestion, context));
}
