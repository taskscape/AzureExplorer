using System.Text.RegularExpressions;

namespace AzureArchitecture.Collector;

// Azure CLI couldn't get a token because its sign-in expired, was revoked or never happened. The message says how to
// sign in again. It is an InvalidOperationException, so callers that report a failed capture still catch it.
public sealed partial class AzureSignInException(string message) : InvalidOperationException(message)
{
    // Reads Azure CLI's error output after a failed command. Only the Microsoft Entra error code and the tenant ID
    // are kept from it, so nothing else the CLI printed, such as trace IDs or account names, reaches a message.
    public static AzureSignInException? FromCliError(string errors)
    {
        if (string.IsNullOrWhiteSpace(errors) || !SignInText().IsMatch(errors))
            return null;
        var code = ErrorCode().Match(errors) is { Success: true } found ? $" ({found.Value})" : "";
        var tenant = Tenant().Match(errors) is { Success: true } named ? " --tenant " + named.Groups[1].Value.ToLowerInvariant() : "";
        return new AzureSignInException($"Azure CLI needs a new sign-in{code}. Run az login{tenant}, then try again.");
    }

    [GeneratedRegex(@"AADSTS\d+|\baz login\b|InteractionRequired|Interactive authentication is needed", RegexOptions.IgnoreCase)]
    private static partial Regex SignInText();

    [GeneratedRegex(@"AADSTS\d{4,6}")]
    private static partial Regex ErrorCode();

    [GeneratedRegex(@"az login\b[^\r\n]*?--tenant[ =]""?([0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})""?")]
    private static partial Regex Tenant();
}
