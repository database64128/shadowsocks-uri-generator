using ShadowsocksUriGenerator.OnlineConfig;
using ShadowsocksUriGenerator.Storage;
using System.Text.Json;

namespace ShadowsocksUriGenerator.CLI
{
    public static class OnlineConfigCommand
    {
        public static async Task<int> GetLinks(string[] usernames, StorageDatabase store, CancellationToken cancellationToken = default)
        {
            var settings = await new SettingsDatabase(store.Options).GetAsync(cancellationToken);
            var admin = new AdminDatabase(store.Options);
            var users = usernames.Length == 0
                ? await admin.ListUsersAsync(cancellationToken)
                : [.. (await Task.WhenAll(usernames.Select(async name => await admin.GetUserAsync(name, cancellationToken)))).OfType<AdminUser>()];
            bool hasError = false;
            bool printApiLinks = !string.IsNullOrEmpty(settings.ApiServerBaseUrl) && !string.IsNullOrEmpty(settings.ApiServerSecretPath);
            if (printApiLinks)
            {
                Console.WriteLine("=== Online Config API URLs and Tokens ===");
                Console.WriteLine();
                foreach (var user in users)
                    PrintUserApiLinks(user.Name, user.DeliverySecret, settings);
                foreach (string missing in usernames.Except(users.Select(x => x.Name), StringComparer.Ordinal))
                {
                    Console.Error.WriteLine($"Error: user {missing} doesn't exist.");
                    hasError = true;
                }
            }
            Console.WriteLine("=== API Docs ===");
            Console.WriteLine();
            Console.WriteLine($"Swagger UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/swagger/");
            Console.WriteLine($"ReDoc UI URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/api-docs/");
            return hasError ? 1 : 0;
        }

        private static void PrintUserApiLinks(string username, string secret, SettingsRecord settings)
        {
            Console.WriteLine($"User:                             {username}");
            OOCv1ApiToken oocv1ApiToken = new(1, settings.ApiServerBaseUrl, settings.ApiServerSecretPath, secret, null);
            string oocv1ApiTokenString = JsonSerializer.Serialize(oocv1ApiToken, OnlineConfigCamelCaseJsonSerializerContext.Default.OOCv1ApiToken);
            Console.WriteLine($"OOCv1 API Token:                  {oocv1ApiTokenString}");
            Console.WriteLine($"OOCv1 API URL:                    {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/ooc/v1/{secret}");
            Console.WriteLine($"Shadowsocks Go Client Config URL: {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/shadowsocks-go/clients/{secret}");
            Console.WriteLine($"Sing Box Outbound Config URL:     {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sing-box/outbounds/{secret}");
            Console.WriteLine($"SIP008 Delivery URL:              {settings.ApiServerBaseUrl}/{settings.ApiServerSecretPath}/sip008/{secret}");
            Console.WriteLine();
        }
    }
}
