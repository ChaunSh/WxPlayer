using System.Text.Json.Serialization;

namespace HyPlayer.NeteaseApi.Models.ResponseModels;

public class EmittedSongDto
{
    [JsonPropertyName("name")] public string? Name { get; set; }
    [JsonPropertyName("id")] public string? Id { get; set; }
    [JsonPropertyName("dt")] public long Duration { get; set; }
    [JsonPropertyName("alia")] public string[]? Alias { get; set; }
    [JsonPropertyName("tns")] public string[]? Translations { get; set; }
    [JsonPropertyName("mv")] public string? MvId { get; set; }
    [JsonPropertyName("s_id")] public string? Sid { get; set; }
    [JsonPropertyName("fee")] public int Fee { get; set; }
    [JsonPropertyName("cd")] public string? CdName { get; set; }
    [JsonPropertyName("no")] public int TrackNumber { get; set; }
    [JsonPropertyName("l")] public object? LowQuality { get; set; }
    [JsonPropertyName("m")] public object? MediumQuality { get; set; }
    [JsonPropertyName("h")] public object? HighQuality { get; set; }
    [JsonPropertyName("sq")] public object? LosslessQuality { get; set; }
    [JsonPropertyName("hr")] public object? HiResQuality { get; set; }
    [JsonPropertyName("al")] public AlbumDto? Album { get; set; }
    [JsonPropertyName("ar")] public ArtistDto[]? Artists { get; set; }
}