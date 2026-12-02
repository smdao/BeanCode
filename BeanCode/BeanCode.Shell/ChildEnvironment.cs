namespace BeanCode.Shell;

/// <summary>
/// The environment a shell command runs with (fix round 2, reviewer R-05, DEV-C91; reworded in fix round 4, R-15): the host's own, minus every variable that looks like a
/// credential. The CLI reads the provider key from <c>OPENAI_API_KEY</c>, and a command the model runs — or any script it starts, an <c>npm test</c> of the repository —
/// could otherwise read it with <c>printenv</c> and send it anywhere. <c>PATH</c>, <c>HOME</c>, <c>LANG</c>, <c>TERM</c>, <c>TMPDIR</c>, <c>SHELL</c>, proxy settings and
/// everything else that does not look like a secret are kept.
/// <para>
/// What this is NOT: a barrier. It removes the secrets from the CHILD's environment, which stops generic tooling (a script that dumps <c>env</c>, CI telemetry, a casual
/// <c>printenv</c>). The host process's own environment is still readable by a command that runs as the same user and goes looking for it
/// (<c>ps eww -p $PPID</c> on macOS, <c>/proc/$PPID/environ</c> on Linux): a command written to find the key can find it. The protection is that such a command needs
/// an approval or YOLO, and the approval prompt shows it (OQ-37).
/// </para>
/// </summary>
/// <remarks>
/// Matching is on the NAME, case-insensitive, and deliberately wide: a wrongly removed variable costs a failing command and an explanation, a kept secret costs
/// the secret. Rules (fix round 2, widened in rounds 3 and 4):
/// <list type="bullet">
/// <item>prefixes <c>OPENAI_</c>, <c>BEANCODE_DEBUG_</c>, <c>BEANCODE_MAX_</c>, <c>BEANCODE_STREAM_</c>, <c>AWS_</c> — except <c>AWS_REGION</c>, <c>AWS_DEFAULT_REGION</c>, <c>AWS_PROFILE</c>, <c>AWS_DEFAULT_PROFILE</c>, which are not secrets;</item>
/// <item>the name ends with <c>TOKEN</c>, <c>SECRET</c>, <c>PASSWORD</c>, <c>PASSWD</c>, <c>APIKEY</c>, <c>API_KEY</c>, <c>SECRET_KEY</c>, <c>SECRET_KEY_BASE</c>, <c>ACCESS_KEY</c>,
/// <c>PRIVATE_KEY</c>, <c>ENCRYPTION_KEY</c>, <c>SIGNING_KEY</c>, <c>MASTER_KEY</c> (bare or with a prefix: <c>SECRET_KEY</c> is the Django/Flask name, <c>GITHUBTOKEN</c>,
/// <c>PGPASSWORD</c>), or with <c>_PWD</c> (<c>MYSQL_PWD</c>), <c>_DSN</c>, <c>_DATABASE_URL</c>, <c>_REDIS_URL</c>, <c>WEBHOOK_URL</c>, <c>_CONNECTION_STRING</c>, <c>_JWT</c>,
/// <c>_PAT</c>, <c>_AUTH</c>, <c>_AUTH_CONFIG</c> (<c>DOCKER_AUTH_CONFIG</c>, <c>NPM_CONFIG_AUTH</c>);</item>
/// <item>the name contains <c>PASSWORD</c>, <c>PASSWD</c>, <c>PASSPHRASE</c>, <c>CREDENTIAL</c>, <c>SESSION_TOKEN</c>, <c>SESSIONTOKEN</c> or <c>PRIVATE_KEY</c>;</item>
/// <item>the name is exactly <c>DATABASE_URL</c>, <c>DSN</c>, <c>REDIS_URL</c>, <c>MONGODB_URI</c>, <c>MONGODB_URL</c>, <c>MONGO_URL</c>, <c>AMQP_URL</c> or <c>SMTP_URL</c> (URLs that carry a password).</item>
/// </list>
/// Kept on purpose: <c>PWD</c> and <c>OLDPWD</c> (the working directory), <c>SSH_AUTH_SOCK</c>, proxy variables, <c>TOKENIZERS_PARALLELISM</c>, <c>KEYBOARD_LAYOUT</c>,
/// <c>AWS_REGION</c> and every other name without one of these shapes. A deny-list cannot know a credential in an arbitrarily named variable (an allow-list of the
/// variables a command needs would): recorded in the port notes (DEV-C91, DEV-C98, DEV-C103).
/// </remarks>
public static class ChildEnvironment
{
    private static readonly string[] SecretPrefixes = ["OPENAI_", "BEANCODE_DEBUG_", "BEANCODE_MAX_", "BEANCODE_STREAM_", "AWS_"];

    // Names that match a prefix above but are settings, not secrets.
    private static readonly string[] KeptNames = ["AWS_REGION", "AWS_DEFAULT_REGION", "AWS_PROFILE", "AWS_DEFAULT_PROFILE"];

    private static readonly string[] SecretSuffixes =
    [
        "TOKEN", "SECRET", "PASSWORD", "PASSWD", "APIKEY", "API_KEY", "SECRET_KEY", "SECRET_KEY_BASE", "ACCESS_KEY", "PRIVATE_KEY", "ENCRYPTION_KEY", "SIGNING_KEY", "MASTER_KEY",
        "_PWD", "_DSN", "_DATABASE_URL", "_REDIS_URL", "WEBHOOK_URL", "_CONNECTION_STRING", "_JWT", "_PAT", "_AUTH", "_AUTH_CONFIG",
    ];

    private static readonly string[] SecretFragments = ["PASSWORD", "PASSWD", "PASSPHRASE", "CREDENTIAL", "SESSION_TOKEN", "SESSIONTOKEN", "PRIVATE_KEY"];

    private static readonly string[] SecretNames = ["DATABASE_URL", "DSN", "REDIS_URL", "MONGODB_URI", "MONGODB_URL", "MONGO_URL", "AMQP_URL", "SMTP_URL"];

    /// <summary>True when a variable of this name must not reach a child shell.</summary>
    public static bool IsSecretName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        foreach (var kept in KeptNames)
        {
            if (string.Equals(name, kept, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }
        }

        foreach (var prefix in SecretPrefixes)
        {
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var suffix in SecretSuffixes)
        {
            if (name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var fragment in SecretFragments)
        {
            if (name.Contains(fragment, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        foreach (var exact in SecretNames)
        {
            if (string.Equals(name, exact, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>Removes every secret-looking variable from <paramref name="environment"/> (the <c>ProcessStartInfo.Environment</c> of the child).</summary>
    public static void Scrub(IDictionary<string, string?> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);

        foreach (var name in environment.Keys.Where(IsSecretName).ToList())
        {
            environment.Remove(name);
        }
    }
}
