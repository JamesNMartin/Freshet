namespace WinTorrent.Network;

/// <summary>A VPN problem with a message that can be shown as it is.</summary>
public class VpnException(string code, string message) : Exception(message)
{
    public const string SignInRejected = "SIGN_IN_REJECTED";

    public string Code { get; } = code;

    /// <summary>Trying again soon cannot help, and could get the account locked.</summary>
    public bool IsFinal => Code == SignInRejected;
}
