using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

[JsonSerializable(typeof(JsonElement))]
[JsonSerializable(typeof(SortedDictionary<string, string>))]
internal partial class NteJsonContext : JsonSerializerContext
{
    internal static NteJsonContext Relaxed { get; } = new(new JsonSerializerOptions
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    });
}
