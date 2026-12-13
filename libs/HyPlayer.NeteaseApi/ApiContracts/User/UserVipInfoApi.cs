using HyPlayer.NeteaseApi.ApiContracts.User;
using HyPlayer.NeteaseApi.Bases;
using HyPlayer.NeteaseApi.Bases.EApiContractBases;
using System.Text.Json.Serialization;

namespace HyPlayer.NeteaseApi.ApiContracts
{
    public static partial class NeteaseApis
    {
        public static UserVipInfoApi UserVipInfoApi => new();
    }
}

namespace HyPlayer.NeteaseApi.ApiContracts.User
{
    public class UserVipInfoApi : EApiContractBase<UserVipInfoRequest, UserVipInfoResponse, ErrorResultBase,
        UserVipInfoActualRequest>
    {
        public override string IdentifyRoute => "/vip/info";
        public override string Url { get; protected set; } = "https://interface.music.163.com/eapi/music-vipmembership/client/vip/info";
        public override string ApiPath { get; protected set; } = "/api/music-vipmembership/client/vip/info";
        public override HttpMethod Method => HttpMethod.Post;

        public override Task MapRequest(ApiHandlerOption option)
        {
            ActualRequest = new UserVipInfoActualRequest
            {
                UserId = Request?.UserId
            };
            return Task.CompletedTask;
        }
    }

    public class UserVipInfoRequest : RequestBase
    {
        public string? UserId { get; set; }
    }

    public class UserVipInfoActualRequest : EApiActualRequestBase
    {
        [JsonPropertyName("userId")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? UserId { get; set; }
    }

    public class UserVipInfoResponse : CodedResponseBase
    {
        [JsonPropertyName("data")] public UserVipInfoDataDto? Data { get; set; }
    }

    public class UserVipInfoDataDto
    {
        [JsonPropertyName("redVipLevel")] public int RedVipLevel { get; set; }
        [JsonPropertyName("associator")] public UserVipItemDto? Associator { get; set; }
        [JsonPropertyName("redplus")] public UserVipItemDto? Redplus { get; set; }
        [JsonPropertyName("musicPackage")] public UserVipItemDto? MusicPackage { get; set; }
    }
}
