using HyPlayer.NeteaseApi.ApiContracts.Song;
using HyPlayer.NeteaseApi.Bases;
using HyPlayer.NeteaseApi.Bases.EApiContractBases;
using System.Text.Json.Serialization;

namespace HyPlayer.NeteaseApi.ApiContracts
{
    public static partial class NeteaseApis
    {
        public static SongMusicDetailApi SongMusicDetailApi => new();
    }
}

namespace HyPlayer.NeteaseApi.ApiContracts.Song
{
    public class SongMusicDetailApi : EApiContractBase<SongMusicDetailRequest, SongMusicDetailResponse, ErrorResultBase,
        SongMusicDetailActualRequest>
    {
        public override string IdentifyRoute => "/song/music/detail";
        public override string Url { get; protected set; } = "https://interface.music.163.com/eapi/song/music/detail/get";
        public override string ApiPath { get; protected set; } = "/api/song/music/detail/get";
        public override HttpMethod Method => HttpMethod.Post;

        public override Task MapRequest(ApiHandlerOption option)
        {
            if (Request is not null)
                ActualRequest = new SongMusicDetailActualRequest { SongId = Request.SongId };
            return Task.CompletedTask;
        }
    }

    public class SongMusicDetailRequest : RequestBase
    {
        public required string SongId { get; set; }
    }

    public class SongMusicDetailActualRequest : EApiActualRequestBase
    {
        [JsonPropertyName("songId")] public required string SongId { get; set; }
    }

    public class SongMusicDetailResponse : CodedResponseBase
    {
        [JsonPropertyName("data")] public SongMusicDetailDataDto? Data { get; set; }
    }

    public class SongMusicDetailDataDto
    {
        [JsonPropertyName("l")] public object? Low { get; set; }
        [JsonPropertyName("m")] public object? Medium { get; set; }
        [JsonPropertyName("h")] public object? High { get; set; }
        [JsonPropertyName("sq")] public object? Lossless { get; set; }
        [JsonPropertyName("hr")] public object? HiRes { get; set; }
        [JsonPropertyName("je")] public object? JyEffect { get; set; }
        [JsonPropertyName("sk")] public object? Sky { get; set; }
        [JsonPropertyName("sks")] public System.Text.Json.JsonElement? SkyVariants { get; set; }
        [JsonPropertyName("jm")] public object? JyMaster { get; set; }
    }
}
