using System.Text.Json.Serialization;

namespace Jellyfin.Plugin.Jellio.Models;

public class StreamDto
{
    [JsonPropertyName("url")]
    public required string Url { get; set; }

    [JsonPropertyName("name")]
    public required string Name { get; set; }

    [JsonPropertyName("description")]
    public required string Description { get; set; }

    [JsonPropertyName("behaviorHints")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StreamBehaviorHints? BehaviorHints { get; set; }
}

public class StreamBehaviorHints
{
    [JsonPropertyName("notWebReady")]
    public bool NotWebReady { get; set; }

    [JsonPropertyName("videoSize")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? VideoSize { get; set; }

    [JsonPropertyName("filename")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Filename { get; set; }
}
