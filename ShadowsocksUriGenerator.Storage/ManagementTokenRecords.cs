namespace ShadowsocksUriGenerator.Storage;

public sealed class ManagementTokenRecord
{
    public int UserId { get; set; }
    public string Name { get; set; } = "";
    public string Hash { get; set; } = "";
}

public sealed class TelegramApprovalRecord
{
    public long TelegramUserId { get; set; }
    public int UserId { get; set; }
}
