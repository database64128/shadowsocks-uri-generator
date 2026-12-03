using ShadowsocksUriGenerator.Chatbot.Telegram.Utils;
using ShadowsocksUriGenerator.Data;
using System.Text;

namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

internal static class NodeFormatting
{
    public static void AppendNode(StringBuilder builder, string group, string nodeName, Node node, Users users) =>
        AppendNodeDetails(builder, group, nodeName,
            new OwnedNodeDetails(node.Host, node.Port, node.Plugin, node.PluginVersion, node.PluginOpts, node.PluginArguments,
                node.Deactivated, [.. node.Tags], [.. node.IdentityPSKs], node.Uuid, node.OwnerId),
            users);

    public static void AppendNodeDetails(StringBuilder builder, string group, string nodeName, OwnedNodeDetails node, Users? users = null)
    {
        builder.AppendLine($"Group: *{ChatHelper.EscapeMarkdownV2Plaintext(group)}*");
        builder.AppendLine($"Node: *{ChatHelper.EscapeMarkdownV2Plaintext(nodeName)}*");
        if (node.Uuid is not null)
        {
            builder.AppendLine($"UUID: {ChatHelper.EscapeMarkdownV2Plaintext(node.Uuid)}");
        }
        builder.AppendLine($"Status: {(node.Deactivated ? "🛑" : "✅")}");
        builder.AppendLine($"Host: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.Host)}`");
        builder.AppendLine($"Port: {node.Port}");

        if (node.Plugin is not null)
        {
            builder.AppendLine($"Plugin: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.Plugin)}`");
        }

        if (node.PluginVersion is not null)
        {
            builder.AppendLine($"Plugin Version: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginVersion)}`");
        }

        if (node.PluginOptions is not null)
        {
            builder.AppendLine($"Plugin Options: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginOptions)}`");
        }

        if (node.PluginArguments is not null)
        {
            builder.AppendLine($"Plugin Arguments: `{ChatHelper.EscapeMarkdownV2CodeBlock(node.PluginArguments)}`");
        }

        if (node.OwnerId is int nodeOwnerId && users is not null && users.TryGetUserById(nodeOwnerId, out var ownerEntry))
        {
            builder.AppendLine($"Owner: {ChatHelper.EscapeMarkdownV2Plaintext(ownerEntry.Key)}");
        }

        builder.AppendLine($"Tags: {node.Tags.Count}");

        foreach (var tag in node.Tags)
        {
            builder.AppendLine(ChatHelper.EscapeMarkdownV2Plaintext($"- {tag}"));
        }

        builder.AppendLine($"iPSKs: {node.IdentityPsks.Count}");

        foreach (var iPSK in node.IdentityPsks)
        {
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
