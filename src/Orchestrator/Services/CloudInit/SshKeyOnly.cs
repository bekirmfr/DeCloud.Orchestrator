using System.Text.RegularExpressions;

namespace DeCloud.Orchestrator.Services.CloudInit;

/// <summary>
/// SSH with keys only: the VM's SSH server takes passwords from nobody but the VM's own node.
/// The node is left out because the terminal and the files in the browser log in from there with
/// the password. Visitors arrive with their own address or with the relay's, never with the node's.
/// </summary>
public static partial class SshKeyOnly
{
    // A Match block wins over every setting outside one, whichever file those are in, so nothing
    // that turns passwords on (cloud-init, the base setup, a template) can undo it.
    // bootcmd runs before the SSH server starts, at every boot.
    private const string Command =
        """- mkdir -p /etc/ssh/sshd_config.d && printf 'Match Address *,!192.168.122.1\n  PasswordAuthentication no\n  KbdInteractiveAuthentication no\n  AuthenticationMethods publickey\n' > /etc/ssh/sshd_config.d/98-decloud-key-only.conf""";

    /// <summary>Whether a setup, not yet filled in, puts the owner's keys into the VM and has a place for the rule.</summary>
    public static bool Fits(string? setup) =>
        setup?.Contains("__SSH_AUTHORIZED_KEYS_BLOCK__", StringComparison.Ordinal) == true && FirstBootCommand().Count(setup) == 1;

    /// <summary>The setup with the rule as its first boot command.</summary>
    public static string AddTo(string setup)
    {
        var indent = FirstBootCommand().Match(setup).Groups["indent"];
        if (!indent.Success)
            throw new InvalidOperationException("The VM's setup has no place for the rule that allows SSH keys only.");
        return setup.Insert(indent.Index, $"{indent.Value}{Command}\n");
    }

    // "bootcmd:" alone on its line, then blank lines and comments, then the first item.
    [GeneratedRegex(@"^bootcmd:[ \t]*(#.*)?\r?\n([ \t]*(#.*)?\r?\n)*(?<indent> *)- ", RegexOptions.Multiline)]
    private static partial Regex FirstBootCommand();
}
