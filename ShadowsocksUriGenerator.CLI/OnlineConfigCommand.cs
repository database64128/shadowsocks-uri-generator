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
            string baseUrl = OOCv1ApiToken.NormalizeBaseUrl(settings.ApiServerBaseUrl);
            if (baseUrl.Length == 0)
            {
                Console.Error.WriteLine("The API server base URL is not configured. Set it with 'ss-uri-gen settings set --api-server-base-url <url>'.");
                return 1;
            }

            var admin = new AdminDatabase(store.Options);
            var users = usernames.Length == 0
                ? await admin.ListUsersAsync(cancellationToken)
                : [.. (await Task.WhenAll(usernames.Select(async name => await admin.GetUserAsync(name, cancellationToken)))).OfType<AdminUser>()];
            bool hasError = false;
            Console.WriteLine("=== Online Config API URLs and Tokens ===");
            Console.WriteLine();
            foreach (var user in users)
                PrintUserApiLinks(user.Name, user.DeliverySecret, baseUrl);
            foreach (string missing in usernames.Except(users.Select(x => x.Name), StringComparer.Ordinal))
            {
                Console.Error.WriteLine($"Error: user {missing} doesn't exist.");
                hasError = true;
            }
            Console.WriteLine("=== API Docs ===");
            Console.WriteLine();
            Console.WriteLine($"Swagger UI URL: {baseUrl}/swagger/");
            Console.WriteLine($"ReDoc UI URL: {baseUrl}/api-docs/");
            return hasError ? 1 : 0;
        }

        private static void PrintUserApiLinks(string username, string secret, string baseUrl)
        {
            Console.WriteLine($"User:                             {username}");
            OOCv1ApiToken oocv1ApiToken = OOCv1ApiToken.Create(baseUrl, secret);
            string oocv1ApiTokenString = JsonSerializer.Serialize(oocv1ApiToken, OnlineConfigCamelCaseJsonSerializerContext.Default.OOCv1ApiToken);
            Console.WriteLine($"OOCv1 API Token:                  {oocv1ApiTokenString}");
            Console.WriteLine($"OOCv1 API URL:                    {baseUrl}/ooc/v1/{secret}");
            Console.WriteLine($"Shadowsocks Go Client Config URL: {baseUrl}/shadowsocks-go/clients/{secret}");
            Console.WriteLine($"Sing Box Outbound Config URL:     {baseUrl}/sing-box/outbounds/{secret}");
            Console.WriteLine($"SIP008 Delivery URL:              {baseUrl}/sip008/{secret}");
            Console.WriteLine();
        }
    }
}
