namespace ShadowsocksUriGenerator.Protocols;

/// <summary>Represents an error that occurred while sending an API request for a group.</summary>
public class GroupApiRequestException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="GroupApiRequestException"/> class.</summary>
    public GroupApiRequestException()
    { }

    /// <summary>Initializes a new instance of the <see cref="GroupApiRequestException"/> class with a specified error message.</summary>
    public GroupApiRequestException(string? message) : base(message)
    { }

    /// <summary>Initializes a new instance of the <see cref="GroupApiRequestException"/> class with a specified error message and inner exception.</summary>
    public GroupApiRequestException(string? message, Exception? innerException) : base(message, innerException)
    { }

    /// <summary>Initializes a new instance of the <see cref="GroupApiRequestException"/> class with a group name, error message, and inner exception.</summary>
    public GroupApiRequestException(string? groupName, string? message, Exception? innerException) : base(message, innerException)
    {
        GroupName = groupName;
    }

    /// <inheritdoc />
    public override string Message
    {
        get
        {
            string s = base.Message;
            if (GroupName is not null)
                s += Environment.NewLine + "Group: " + GroupName;
            return s;
        }
    }

    /// <summary>
    /// Gets the name of the group for which the API request failed.
    /// </summary>
    public string? GroupName { get; }
}
