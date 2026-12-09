using System.Linq;
using System.Threading.Tasks;
using Coflnet.Sky.Core;
using Coflnet.Sky.PlayerName;

namespace Coflnet.Sky.Api.Services.Mcp;

/// <summary>Looks up account data of the calling user.</summary>
public static class McpAccount
{
    /// <summary>The most recently used verified minecraft account of the user, null if none.</summary>
    public static async Task<string> GetMinecraftUuid(McpCall call)
    {
        var connect = call.Service<McConnect.Api.IConnectApi>();
        var user = await connect.ConnectUserUserIdGetAsync(call.Principal.User.Id.ToString());
        return user?.Accounts?.Where(a => a.Verified).OrderByDescending(a => a.LastRequestedAt).FirstOrDefault()?.AccountUuid;
    }

    /// <summary>Uuid and name of the verified minecraft account, throws if there is none.</summary>
    public static async Task<(string uuid, string name)> RequireMinecraft(McpCall call)
    {
        var uuid = await GetMinecraftUuid(call)
            ?? throw new CoflnetException("no_verified_account", "The user has no verified minecraft account, verify one with the mod first");
        var name = await call.Service<PlayerNameService>().GetName(uuid);
        return (uuid, name);
    }
}
