using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Storage;
using System.Text;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

internal static class NodeFormatting
{
    public static void AppendNodeDetails(StringBuilder builder, string group, string nodeName, OwnedNodeDetails node, string? ownerName = null)
    {
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
        builder.AppendLine($"Node: *{ChatHelper.EscapeMarkdownV2Plaintext(nodeName)}*");
        if (node.Uuid is not null)
        {
            builder.AppendLine($"UUID: {ChatHelper.EscapeMarkdownV2Plaintext(node.Uuid.Value.ToString())}");
        }
        builder.AppendLine($"Status: {(node.Deactivated ? "🛑" : "✅")}");
        builder.AppendLine($"Host: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.Host)}`");
        builder.AppendLine($"Port: {node.Port}");
        builder.AppendLine($"TFO: {(node.TcpFastOpen ? "true" : "false")}");

        if (!string.IsNullOrEmpty(node.Plugin))
        {
            builder.AppendLine($"Plugin: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.Plugin)}`");
        }

        if (!string.IsNullOrEmpty(node.PluginVersion))
        {
            builder.AppendLine($"Plugin Version: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginVersion)}`");
        }

        if (!string.IsNullOrEmpty(node.PluginOptions))
        {
            builder.AppendLine($"Plugin Options: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginOptions)}`");
        }

        if (!string.IsNullOrEmpty(node.PluginArguments))
        {
            builder.AppendLine($"Plugin Arguments: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginArguments)}`");
        }

        if (node.OwnerId is not null && ownerName is not null)
        {
            builder.AppendLine($"Owner: {ChatHelper.EscapeMarkdownV2Plaintext(ownerName)}");
        }

        builder.AppendLine($"Tags: {node.Tags.Count}");

        foreach (var tag in node.Tags)
        {
            builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {tag}"));
        }

        builder.AppendLine($"iPSKs: {node.IdentityPsks.Count}");

        foreach (var iPSK in node.IdentityPsks)
        {
            if (!string.IsNullOrEmpty(iPSK))
                builder.AppendLine($"\\- `{ChatHelper.EscapeMarkdownV2CodeBlock(iPSK)}`");
        }
    }

    public static void AppendSsmv1Server(StringBuilder builder, string group, Ssmv1ServerDetails server)
    {
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
        builder.AppendLine($"Base URI: `{ChatHelper.EscapeMarkdownV2CodeBlock(server.BaseUri)}`");
        builder.AppendLine($"Method: `{ChatHelper.EscapeMarkdownV2CodeBlock(server.ServerMethod)}`");

        if (server.Server is not null)
        {
            builder.AppendLine($"Server: {ChatHelper.EscapeMarkdownV2Plaintext(server.Server)}");
        }

        if (server.ApiVersion is not null)
        {
            builder.AppendLine($"API Version: {ChatHelper.EscapeMarkdownV2Plaintext(server.ApiVersion)}");
        }
    }
}
