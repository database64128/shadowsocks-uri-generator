namespace ShadowsocksUriGenerator.Chatbot.Telegram.Commands;

/// <summary>The single source of truth for bot command metadata and handlers.</summary>
public static class CommandRegistry
{
    public static BotCommandDefinition[] CreateDefinitions()
    {
        BotCommandDefinition[] commands =
        [
            new("start", "Cleared for takeoff!", false, false, AuthCommands.StartAsync),

            new("list_users", "List all users", false, false, ListCommands.ListUsersAsync),
            new("list_nodes", "List visible nodes, optionally from one group", false, false, ListCommands.ListNodesAsync),
            new("list_groups", "List public groups and your private groups", false, false, ListCommands.ListGroupsAsync),
            new("list_group_members", "List members of a group; owners also see type and credential status", false, false, ListCommands.ListGroupMembersAsync),
            new("list_owned_nodes", "List nodes owned by you or the specified user", false, false, ListCommands.ListOwnedNodesAsync),
            new("list_owned_groups", "List groups owned by you or the specified user", false, false, ListCommands.ListOwnedGroupsAsync),
            new("get_user_data_usage", "Get data usage statistics of the associated user or the specified user", false, false, DataCommands.GetUserDataUsageAsync),
            new("get_user_data_limit", "Get data limit settings of the associated user or the specified user", false, false, DataCommands.GetUserDataLimitAsync),
            new("get_group_data_usage", "Get data usage statistics of owned groups or the specified group", false, false, DataCommands.GetGroupDataUsageAsync),
            new("get_group_data_limit", "Get data limit settings of the specified group", false, false, DataCommands.GetGroupDataLimitAsync),
            new("delete_group_data_usage", "Delete SSMv1 traffic samples of an owned group: <group> from=yyyy-MM-dd to=yyyy-MM-dd, or timestamps with THH:mm:ss", true, false, DataCommands.DeleteGroupDataUsageAsync),
            new("report", "Generate server usage report", false, false, ReportCommand.ReportAsync),
            new("report_csv", "Generate server usage report in CSV format", false, false, ReportCommand.ReportCsvAsync),

            new("register", "Register with a one-time registration token", true, true, RegistrationCommands.RegisterAsync),
            new("link", "Link using a one-time bot link token", true, true, RegistrationCommands.LinkAsync),
            new("unlink", "Unlink your Telegram account from the user", true, false, ResourceCommands.UnlinkAsync),
            new("rotate_delivery", "Refresh your online config delivery secret", true, false, RegistrationCommands.RotateDeliveryAsync),
            new("get_ss_links", "Get your ss:// links to all servers or servers from the specified group", true, false, CredCommands.GetSsLinksAsync),
            new("get_online_config_links", "Get online config API URLs and tokens", true, false, CredCommands.GetOnlineConfigLinksAsync),
            new("get_credentials", "Get your credentials to all servers or servers from the specified group", true, false, CredCommands.GetCredentialsAsync),

            new("group_create", "Create a group you own: <group>", true, false, ResourceCommands.GroupCreateAsync),
            new("group_rename", "Rename an owned group: <group> <new_name>", true, false, ResourceCommands.GroupRenameAsync),
            new("group_delete", "Delete an owned group: <group>", true, false, ResourceCommands.GroupDeleteAsync),
            new("node_create", "Create an owned node: <group> <node> host=... port=... [plugin=...] [tags=a,b]", true, true, ResourceCommands.NodeCreateAsync),
            new("node_update", "Update an owned node: <group> <node> [host=...] [port=...] [plugin=...]", true, true, ResourceCommands.NodeUpdateAsync),
            new("node_rename", "Rename an owned node: <group> <node> <new_name>", true, false, ResourceCommands.NodeRenameAsync),
            new("node_delete", "Delete an owned node: <group> <node>", true, false, ResourceCommands.NodeDeleteAsync),
            new("ssmv1_get", "Show a group's SSMv1 server: <group>", true, false, ResourceCommands.Ssmv1GetAsync),
            new("ssmv1_set", "Set a group's SSMv1 server: <group> [base_uri] [method=...]", true, true, ResourceCommands.Ssmv1SetAsync),
            new("ssmv1_remove", "Remove a group's SSMv1 server: <group>", true, false, ResourceCommands.Ssmv1RemoveAsync),
            new("group_credentials", "List member credentials of an owned group: <group>", true, false, ResourceCommands.GroupCredentialsAsync),
            new("group_generate_credentials", "Generate member credentials in an owned group: <group> <method> [user...] [--all] [--force]", true, false, ResourceCommands.GroupGenerateCredentialsAsync),
            new("group_list_user_psks", "List user PSKs of an owned group: <group>", true, false, ResourceCommands.GroupListUserPsksAsync),
            new("group_credential_set", "Set a member credential in an owned group: <group> <user> <method> <password>", true, true, ResourceCommands.GroupCredentialSetAsync),
            new("group_credential_remove", "Remove a member credential from an owned group: <group> <user>", true, false, ResourceCommands.GroupCredentialRemoveAsync),
            new("group_member_add", "Add users to an owned private group: <group> <user> [user...]", true, false, ResourceCommands.GroupMemberAddAsync),
            new("group_member_remove", "Remove users from an owned private group: <group> <user> [user...]", true, false, ResourceCommands.GroupMemberRemoveAsync),
            new("group_type_set", "Set an owned group to public or private: <group> public|private", true, false, ResourceCommands.GroupTypeSetAsync),
            new("group_pull", "Pull server information for owned groups: [group...]", true, false, ResourceCommands.GroupPullAsync),
            new("group_deploy", "Deploy local configurations to owned groups: [group...]", true, false, ResourceCommands.GroupDeployAsync),
            new("token_add", "Add a management token hash", true, true, ManagementTokenCommands.TokenAddAsync),
            new("token_generate", "Generate a management token", true, true, ManagementTokenCommands.TokenGenerateAsync),
            new("token_list", "List management token names", true, false, ManagementTokenCommands.TokenListAsync),
            new("token_revoke", "Revoke a management token", true, false, ManagementTokenCommands.TokenRevokeAsync),
        ];
        return commands;
    }
}
