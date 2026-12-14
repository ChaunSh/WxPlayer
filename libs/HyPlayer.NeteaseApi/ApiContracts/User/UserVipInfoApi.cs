using HyPlayer.NeteaseApi.ApiContracts.User;
using HyPlayer.NeteaseApi.Bases;
using HyPlayer.NeteaseApi.Bases.ApiContractBases;
using HyPlayer.NeteaseApi.Bases.WeApiContractBases;
using System.Text.Json.Serialization;

namespace HyPlayer.NeteaseApi.ApiContracts
{
    public static partial class NeteaseApis
    {
        public static UserVipInfoApi UserVipInfoApi => new();
        public static UserVipFrontInfoApi UserVipFrontInfoApi => new();
    }
}

namespace HyPlayer.NeteaseApi.ApiContracts.User
{
    public class UserVipInfoApi : WeApiContractBase<UserVipInfoRequest, UserVipInfoResponse, ErrorResultBase,
        UserVipInfoActualRequest>
    {
        public override string IdentifyRoute => "/vip/info/v2";
        public override string Url { get; protected set; } = "https://music.163.com/weapi/music-vipmembership/client/vip/info";
        public override HttpMethod Method => HttpMethod.Post;

        public override Task MapRequest(ApiHandlerOption option)
        {
            ActualRequest = new UserVipInfoActualRequest
            {
                Uid = Request?.UserId
            };
            return Task.CompletedTask;
        }
    }

    public class UserVipFrontInfoApi : WeApiContractBase<UserVipInfoRequest, UserVipInfoResponse, ErrorResultBase,
        UserVipInfoActualRequest>
    {
        public override string IdentifyRoute => "/vip/info";
        public override string Url { get; protected set; } = "https://music.163.com/weapi/music-vipmembership/front/vip/info";
        public override HttpMethod Method => HttpMethod.Post;

        public override Task MapRequest(ApiHandlerOption option)
        {
            ActualRequest = new UserVipInfoActualRequest
            {
                Uid = Request?.UserId
            };
            return Task.CompletedTask;
        }
    }

    public class UserVipInfoRequest : RequestBase
    {
        public string? UserId { get; set; }
    }

    public class UserVipInfoActualRequest : WeApiActualRequestBase
    {
        [JsonPropertyName("uid")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Uid { get; set; }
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
