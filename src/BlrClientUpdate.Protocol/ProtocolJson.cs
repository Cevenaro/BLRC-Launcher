using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace BlrClientUpdate.Protocol;

/// <summary>
/// Shared <see cref="JsonSerializerOptions"/> instances guaranteeing identical snake_case wire serialization
/// across <c>Server</c>, <c>Cli</c>, <c>Launcher</c>, and <c>Tests</c>.
/// </summary>
public static class ProtocolJson
{
    /// <summary>
    /// Standard compact UTF-8 wire JSON options using snake_case property names.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = CreateOptions(writeIndented: false);

    /// <summary>
    /// Human-readable indented UTF-8 JSON options using the exact same converters and naming policy as <see cref="Options"/>.
    /// </summary>
    public static JsonSerializerOptions IndentedOptions { get; } = CreateOptions(writeIndented: true);

    /// <summary>
    /// Canonical compact JSON options used when serializing <see cref="ClientReleaseManifest"/> into <c>signed_manifest</c>.
    /// </summary>
    public static JsonSerializerOptions CanonicalManifestOptions { get; } = CreateOptions(writeIndented: false);

    private static JsonSerializerOptions CreateOptions(bool writeIndented)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            WriteIndented = writeIndented,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            DefaultIgnoreCondition = JsonIgnoreCondition.Never,
            AllowTrailingCommas = false,
            ReadCommentHandling = JsonCommentHandling.Disallow
        };

        options.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
        options.Converters.Add(new ReleaseVersionJsonConverter());
        return options;
    }
}
