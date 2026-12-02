using ShadowsocksUriGenerator.Data;
using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Storage;
using System.Text.Json;

namespace ShadowsocksUriGenerator.CLI
{
    public static class OnlineConfigCommand
    {
        public static async Task<int> Generate(string[] usernames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return await GenerateFiles(snapshot.Users, snapshot.Nodes, snapshot.Settings, usernames, cancellationToken);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (loadedNodes, loadNodesErrMsg) = await Nodes.LoadNodesAsync(cancellationToken);
            if (loadNodesErrMsg is not null)
            {
                Console.WriteLine(loadNodesErrMsg);
                return 1;
            }
            using var nodes = loadedNodes;

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }
            return await GenerateFiles(users, nodes, settings, usernames, cancellationToken);
        }

        private static async Task<int> GenerateFiles(Users users, Nodes nodes, Settings settings, string[] usernames, CancellationToken cancellationToken)
        {
            var errMsg = await SIP008StaticGen.GenerateAndSave(users, nodes, settings, cancellationToken, usernames);
            if (errMsg is not null)
            {
                Console.WriteLine(errMsg);
                return 1;
            }

            return 0;
        }

        public static async Task<int> GetLinks(string[] usernames, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                return PrintLinks(snapshot.Users, snapshot.Settings, usernames);
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }
            return PrintLinks(users, settings, usernames);
        }

        private static int PrintLinks(Users users, Settings settings, string[] usernames)
        {
            var commandResult = 0;
            var printApiLinks = !string.IsNullOrEmpty(settings.ApiServerBaseUrl) && !string.IsNullOrEmpty(settings.ApiServerSecretPath);
            var printStaticLinks = !string.IsNullOrEmpty(settings.OnlineConfigDeliveryRootUri);

            if (printApiLinks)
            {
                Console.WriteLine("=== Online Config API URLs and Tokens ===");
                Console.WriteLine();

                if (usernames.Length == 0)
                {
                    foreach (var userEntry in users.UserDict)
                    {
                        PrintUserApiLinks(userEntry.Key, userEntry.Value, settings);
                    }
                }
                else
                {
                    foreach (var username in usernames)
                    {
                        if (users.UserDict.TryGetValue(username, out User? user))
                        {
                            PrintUserApiLinks(username, user, settings);
                        }
                        else
                        {
                            Console.WriteLine($"Error: user {username} doesn't exist.");
                            commandResult -= 2;
                        }
                    }
                }
            }

            if (printStaticLinks)
            {
                Console.WriteLine("=== Online Config Static URLs ===");
                Console.WriteLine();

                if (usernames.Length == 0)
                {
                    foreach (var userEntry in users.UserDict)
                    {
                        PrintUserStaticLinks(userEntry.Key, userEntry.Value, settings);
                    }
                }
                else
                {
                    foreach (var username in usernames)
                    {
                        if (users.UserDict.TryGetValue(username, out User? user))
                        {
                            PrintUserStaticLinks(username, user, settings);
                        }
                        else
                        {
                            Console.WriteLine($"Error: user {username} doesn't exist.");
                            commandResult -= 2;
                        }
                    }
                }
            }

            Console.WriteLine("=== API Docs ===");
            Console.WriteLine();
            Console.WriteLine($"Swagger UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/swagger/");
            Console.WriteLine($"ReDoc UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/api-docs/");

            return commandResult;

            static void PrintUserStaticLinks(string username, User user, Settings settings)
            {
                Console.WriteLine($"User: {username}");

                Console.WriteLine($"{settings.OnlineConfigDeliveryRootUri}/{user.DeliverySecret}.json");

                if (settings.OnlineConfigDeliverByGroup)
                {
                    foreach (var group in user.Memberships.Keys)
                    {
                        Console.WriteLine($"{settings.OnlineConfigDeliveryRootUri}/{user.DeliverySecret}/{Uri.EscapeDataString(group)}.json");
                    }
                }

                Console.WriteLine();
            }

            static void PrintUserApiLinks(string username, User user, Settings settings)
            {
                Console.WriteLine($"User:                             {username}");

                OOCv1ApiToken oocv1ApiToken = new(1, settings.ApiServerBaseUrl, settings.ApiServerSecretPath, user.DeliverySecret, null);
                string oocv1ApiTokenString = JsonSerializer.Serialize(oocv1ApiToken, OnlineConfigCamelCaseJsonSerializerContext.Default.OOCv1ApiToken);

                Console.WriteLine($"OOCv1 API Token:                  {oocv1ApiTokenString}");
                Console.WriteLine($"OOCv1 API URL:                    {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/ooc/v1/{user.DeliverySecret}");
                Console.WriteLine($"Shadowsocks Go Client Config URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/shadowsocks-go/clients/{user.DeliverySecret}");
                Console.WriteLine($"Sing Box Outbound Config URL:     {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sing-box/outbounds/{user.DeliverySecret}");
                Console.WriteLine($"SIP008 Delivery URL:              {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sip008/{user.DeliverySecret}");

                Console.WriteLine();
            }
        }

        public static async Task<int> Clean(string[] usernames, bool _, SnapshotStore? store = null, CancellationToken cancellationToken = default)
        {
            if (store is not null)
            {
                using var snapshot = await store.LoadAsync(cancellationToken);
                SIP008StaticGen.Remove(snapshot.Users, snapshot.Settings, usernames);
                return 0;
            }
            var (users, loadUsersErrMsg) = await Users.LoadUsersAsync(cancellationToken);
            if (loadUsersErrMsg is not null)
            {
                Console.WriteLine(loadUsersErrMsg);
                return 1;
            }

            var (settings, loadSettingsErrMsg) = await Settings.LoadSettingsAsync(cancellationToken);
            if (loadSettingsErrMsg is not null)
            {
                Console.WriteLine(loadSettingsErrMsg);
                return 1;
            }

            SIP008StaticGen.Remove(users, settings, usernames);

            return 0;
        }
    }
}
