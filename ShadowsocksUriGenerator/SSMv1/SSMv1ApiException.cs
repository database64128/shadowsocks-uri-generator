namespace ShadowsocksUriGenerator.SSMv1;

/// <summary>Represents an error returned by an SSMv1 API endpoint.</summary>
public class SSMv1ApiException : Exception
{
    /// <summary>Initializes a new instance of the <see cref="SSMv1ApiException"/> class.</summary>
    public SSMv1ApiException()
    { }

    /// <summary>Initializes a new instance of the <see cref="SSMv1ApiException"/> class with a specified error message.</summary>
    public SSMv1ApiException(string? message) : base(message)
    { }

    /// <summary>Initializes a new instance of the <see cref="SSMv1ApiException"/> class with a specified error message and inner exception.</summary>
    public SSMv1ApiException(string? message, Exception? innerException) : base(message, innerException)
    { }

    /// <summary>Initializes a new instance of the <see cref="SSMv1ApiException"/> class from an <see cref="SSMv1Error"/> response.</summary>
    public SSMv1ApiException(SSMv1Error? error) : base(error?.Error)
    { }
}
