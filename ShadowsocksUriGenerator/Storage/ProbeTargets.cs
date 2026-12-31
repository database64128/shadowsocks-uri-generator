using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;

namespace ShadowsocksUriGenerator.Storage;

/// <summary>Describes what a probe currently knows about a node.</summary>
public enum ProbeNodeStatus
{
    /// <summary>The node is up, or the probe has no current observation of it.</summary>
    Up,

    /// <summary>The node reached the probe's number of consecutive failures.</summary>
    Down,

    /// <summary>The probe cannot test the node, which is deactivated, uses a plugin, or belongs to a group without a credential for the probe owner.</summary>
    Unprobeable,
}

/// <summary>Describes a node to test and the probe owner's credential for it.</summary>
public sealed record ProbeTarget(
    int NodeId,
    Guid NodeUuid,
    long EndpointVersion,
    string CredentialHash,
    string Host,
    int Port,
    bool TcpFastOpen,
    string Method,
    string Password,
    IReadOnlyList<string> IdentityPsks);

internal sealed record ProbeCredential(string Method, string Password, string Hash);

/// <summary>Decides which nodes a probe can test and whether a stored state still applies to a node.</summary>
public static class ProbeTargets
{
    /// <summary>Computes the fingerprint that ties probe results to a membership credential.</summary>
    public static string HashCredential(string? method, string? password)
    {
        // Length prefixes keep the fields unambiguous, and "-" distinguishes null from an empty string.
        static string Encode(string? value) => value is null ? "-\0" : $"{value.Length}\0{value}";
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(Encode(method) + Encode(password))));
    }

    /// <summary>
    /// Evaluates a probe's status for a node, using the credential of the probe's owner. A state counts only while it matches
    /// the node's current endpoint version and that credential; otherwise the returned state is null.
    /// </summary>
    public static (ProbeNodeStatus Status, ProbeNodeStateRecord? State) Evaluate(
        ProbeRecord probe, NodeRecord node, string? credentialHash, ProbeNodeStateRecord? state)
    {
        if (credentialHash is null || EndpointExclusion(node) is not null)
            return (ProbeNodeStatus.Unprobeable, null);
        if (state is null || state.EndpointVersion != node.EndpointVersion || state.CredentialHash != credentialHash)
            return (ProbeNodeStatus.Up, null);
        return (state.ConsecutiveFailures >= probe.DownConsecutiveFailures ? ProbeNodeStatus.Down : ProbeNodeStatus.Up, state);
    }

    internal static async Task<Dictionary<(int UserId, int GroupId), ProbeCredential>> LoadCredentialsAsync(
        StorageContext db, int[] userIds, CancellationToken cancellationToken, int[]? groupIds = null)
    {
        var query = db.Memberships.AsNoTracking().Where(x => userIds.Contains(x.UserId) && x.Method != "" && x.Password != "");
        if (groupIds is not null)
            query = query.Where(x => EF.Parameter(groupIds).Contains(x.GroupId));
        return await query
            .ToDictionaryAsync(
                x => (x.UserId, x.GroupId),
                x => new ProbeCredential(x.Method, x.Password, HashCredential(x.Method, x.Password)),
                cancellationToken);
    }

    internal static string? EndpointExclusion(NodeRecord node) =>
        node.Deactivated ? "node deactivated" : !string.IsNullOrEmpty(node.Plugin) ? "node uses a plugin" : null;

    /// <summary>
    /// Loads the nodes that a user's probe can test, or only those of the given nodes, without their identity PSKs.
    /// A single-stack probe only gets address literals of its family.
    /// </summary>
    internal static async Task<ProbeTarget[]> LoadAsync(
        StorageContext db, int ownerUserId, bool ipv4, bool ipv6, Guid[]? nodeUuids, CancellationToken cancellationToken)
    {
        var nodes = db.Nodes.AsNoTracking();
        nodes = nodeUuids is null
            ? nodes.Include(x => x.Values.Where(v => v.IsIdentityPsk).OrderBy(v => v.Position))
            : nodes.Where(x => EF.Parameter(nodeUuids).Contains(x.Uuid));
        var rows = await (from node in nodes
                          join membership in db.Memberships on node.GroupId equals membership.GroupId
                          where membership.UserId == ownerUserId && membership.Method != "" && membership.Password != ""
                          orderby node.Id
                          select new { Node = node, membership.Method, membership.Password })
            .ToArrayAsync(cancellationToken);
        var hashes = rows.DistinctBy(x => x.Node.GroupId).ToDictionary(x => x.Node.GroupId, x => HashCredential(x.Method, x.Password));
        return [.. rows.Where(x => EndpointExclusion(x.Node) is null && MatchesAddressFamily(x.Node.Host, ipv4, ipv6)).Select(x => new ProbeTarget(
            x.Node.Id, x.Node.Uuid, x.Node.EndpointVersion, hashes[x.Node.GroupId], x.Node.Host, x.Node.Port, x.Node.TcpFastOpen,
            x.Method, x.Password, [.. x.Node.Values.Select(v => v.Value)]))];
    }

    private static bool MatchesAddressFamily(string host, bool ipv4, bool ipv6) => ipv4 && ipv6 || Uri.CheckHostName(host) switch
    {
        UriHostNameType.IPv4 => ipv4,
        UriHostNameType.IPv6 => ipv6,
        _ => false,
    };
}
