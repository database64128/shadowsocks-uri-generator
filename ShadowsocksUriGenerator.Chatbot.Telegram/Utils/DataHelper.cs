using ShadowsocksUriGenerator.Data;
using System.Diagnostics.CodeAnalysis;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Utils
{
    public static class DataHelper
    {
        public static bool TryLocateUserFromUuid(string userUuid, Users users, [NotNullWhen(true)] out KeyValuePair<string, User>? userEntry)
        {
            if (users.TryGetUserByDeliverySecret(userUuid, out var user))
            {
                userEntry = user;
                return true;
            }
            userEntry = null;
            return false;
        }
    }
}
