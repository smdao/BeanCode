using Xunit;
using BeanCode.Shell;

namespace BeanCode.Tests;

// Fix round 2, reviewer R-05 (DEV-C91): a shell command does not inherit the provider key or any other credential-looking variable of the host process.
// The planted variables carry unique names and values that are not shaped like a key (no real secret is involved).
public sealed class ChildEnvironmentTests : IDisposable
{
    private readonly TempWorkspace _ws = new();
    private readonly List<string> _planted = [];

    public void Dispose()
    {
        foreach (var name in _planted)
        {
            Environment.SetEnvironmentVariable(name, null);
        }

        _ws.Dispose();
    }

    private string Plant(string name, string value)
    {
        Environment.SetEnvironmentVariable(name, value);
        _planted.Add(name);
        return name;
    }

    [Theory]
    [InlineData("OPENAI_API_KEY")]
    [InlineData("OPENAI_BASE_URL")]
    [InlineData("OPENAI_MODEL")]
    [InlineData("openai_api_key")]
    [InlineData("BEANCODE_DEBUG_LOG_FILE")]
    [InlineData("BEANCODE_MAX_OUTPUT_TOKENS")]
    [InlineData("BEANCODE_STREAM_IDLE_TIMEOUT_MS")]
    [InlineData("ANTHROPIC_API_KEY")]
    [InlineData("DASHSCOPE_API_KEY")]
    [InlineData("MY_SERVICE_APIKEY")]
    [InlineData("GITHUB_TOKEN")]
    [InlineData("GH_TOKEN")]
    [InlineData("NPM_TOKEN")]
    [InlineData("SLACK_BOT_TOKEN")]
    [InlineData("CLIENT_SECRET")]
    [InlineData("DB_PASSWORD")]
    [InlineData("MYSQL_PASSWD")]
    [InlineData("AWS_ACCESS_KEY_ID")]
    [InlineData("AWS_SECRET_ACCESS_KEY")]
    [InlineData("AWS_SESSION_TOKEN")]
    [InlineData("STRIPE_SECRET_KEY")]
    [InlineData("SSH_PRIVATE_KEY")]
    [InlineData("GOOGLE_CREDENTIALS")]
    [InlineData("TOKEN")]
    [InlineData("password")]
    [InlineData("API_KEY")]
    [InlineData("Secret")]
    // fix round 3 (tester V2-04): names without the underscore shape, and the well-known credential variables of databases, registries and clouds
    [InlineData("PGPASSWORD")]
    [InlineData("MYSQL_PWD")]
    [InlineData("REDIS_PWD")]
    [InlineData("GITHUBTOKEN")]
    [InlineData("CLIENTSECRET")]
    [InlineData("MYAPIKEY")]
    [InlineData("DATABASE_URL")]
    [InlineData("database_url")]
    [InlineData("PRIMARY_DATABASE_URL")]
    [InlineData("SENTRY_DSN")]
    [InlineData("DSN")]
    [InlineData("DOCKER_AUTH_CONFIG")]
    [InlineData("NPM_CONFIG_AUTH")]
    [InlineData("NPM_CONFIG__AUTHTOKEN")]
    [InlineData("REGISTRY_AUTH")]
    [InlineData("GOOGLE_APPLICATION_CREDENTIALS")]
    [InlineData("SERVICE_CREDENTIAL_FILE")]
    [InlineData("AZURE_SESSIONTOKEN")]
    [InlineData("MY_SESSION_TOKEN_FILE")]
    [InlineData("TLS_PRIVATE_KEY")]
    [InlineData("TLS_PRIVATE_KEY_PATH")]
    [InlineData("JWT_SIGNING_KEY")]
    [InlineData("DISK_ENCRYPTION_KEY")]
    [InlineData("VAULT_MASTER_KEY")]
    [InlineData("MYSQL_PASSWORD_FILE")]
    [InlineData("DB_PASSWD")]
    // fix round 4 (lead brief F, tester V3-04, reviewer R-18): the bare spellings of the key rules and the URLs that carry a password
    [InlineData("SECRET_KEY")]
    [InlineData("SECRET_KEY_BASE")]
    [InlineData("RAILS_SECRET_KEY_BASE")]
    [InlineData("ACCESS_KEY")]
    [InlineData("AWS_ACCESS_KEY")]
    [InlineData("ENCRYPTION_KEY")]
    [InlineData("SIGNING_KEY")]
    [InlineData("MASTER_KEY")]
    [InlineData("MYAPP_MASTER_KEY")]
    [InlineData("PRIVATE_KEY")]
    [InlineData("GPG_PASSPHRASE")]
    [InlineData("KEY_PASSPHRASE_FILE")]
    [InlineData("REDIS_URL")]
    [InlineData("CACHE_REDIS_URL")]
    [InlineData("MONGODB_URI")]
    [InlineData("MONGO_URL")]
    [InlineData("AMQP_URL")]
    [InlineData("SMTP_URL")]
    [InlineData("SLACK_WEBHOOK_URL")]
    [InlineData("webhook_url")]
    [InlineData("AZURE_STORAGE_CONNECTION_STRING")]
    [InlineData("CI_JOB_JWT")]
    [InlineData("GH_PAT")]
    public void A_credential_looking_name_is_removed(string name) => Assert.True(ChildEnvironment.IsSecretName(name), name);

    [Theory]
    [InlineData("PATH")]
    [InlineData("HOME")]
    [InlineData("LANG")]
    [InlineData("LC_ALL")]
    [InlineData("TERM")]
    [InlineData("TMPDIR")]
    [InlineData("SHELL")]
    [InlineData("USER")]
    [InlineData("PWD")]
    [InlineData("EDITOR")]
    [InlineData("HTTP_PROXY")]
    [InlineData("NO_COLOR")]
    [InlineData("DOTNET_ROOT")]
    [InlineData("KEYBOARD_LAYOUT")] // contains KEY but is not an API key
    [InlineData("TOKENIZERS_PARALLELISM")] // starts with TOKEN, not a credential
    [InlineData("MONKEY")]
    [InlineData("SECRETARY")]
    // the working directory, the identity and the locale of the user stay (fix round 3)
    [InlineData("OLDPWD")]
    // fix round 4 (lead brief F): AWS settings that are not secrets stay, so the aws CLI keeps its region and profile
    [InlineData("AWS_REGION")]
    [InlineData("AWS_DEFAULT_REGION")]
    [InlineData("AWS_PROFILE")]
    [InlineData("aws_profile")]
    [InlineData("LOGNAME")]
    [InlineData("TZ")]
    [InlineData("LC_CTYPE")]
    [InlineData("SSH_AUTH_SOCK")]
    [InlineData("XDG_RUNTIME_DIR")]
    [InlineData("COLORTERM")]
    [InlineData("GIT_AUTHOR_NAME")]
    [InlineData("AUTHOR")]
    [InlineData("DATABASE_NAME")]
    [InlineData("DSN_PREFIX")]
    [InlineData("NODE_PATH")]
    [InlineData("REDIS_HOST")]
    [InlineData("REDIS_PORT")]
    [InlineData("MONGODB_DATABASE")]
    [InlineData("WEBHOOK_PORT")]
    [InlineData("PATTERN")]
    [InlineData("KEY")]
    [InlineData("SSH_KEY_TYPE")]
    public void An_ordinary_name_is_kept(string name) => Assert.False(ChildEnvironment.IsSecretName(name), name);

    [Fact]
    public void Scrub_removes_exactly_the_credential_looking_variables()
    {
        var environment = new Dictionary<string, string?>
        {
            ["PATH"] = "/usr/bin",
            ["HOME"] = "/home/x",
            ["OPENAI_API_KEY"] = "planted",
            ["github_token"] = "planted",
            ["AWS_SECRET_ACCESS_KEY"] = "planted",
            ["BEANCODE_DEBUG_LOG_FILE"] = "/tmp/log",
            ["LANG"] = "C",
        };

        ChildEnvironment.Scrub(environment);

        Assert.Equal(["HOME", "LANG", "PATH"], environment.Keys.Order(StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public async Task A_command_run_by_the_real_executor_does_not_see_a_planted_credential_but_sees_the_ordinary_environment()
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        var id = Guid.NewGuid().ToString("N");
        var key = Plant($"QHTEST_{id}_API_KEY", "planted-value-1");
        var token = Plant($"qhtest_{id}_token", "planted-value-2");
        var secret = Plant($"QHTEST_{id}_SECRET", "planted-value-3");
        var visible = Plant($"QHTEST_{id}_VISIBLE", "visible-value");
        var executor = new ProcessShellExecutor();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));

        var result = await executor.ExecuteAsync(
            new BeanCode.Harness.Core.Tools.ShellExecutionRequest($"printenv; echo ---; echo \"PATH=$PATH\"", _ws.Root),
            cts.Token);

        Assert.Equal(0, result.ExitCode);
        Assert.DoesNotContain(key, result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(token, result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain(secret, result.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("planted-value", result.Output, StringComparison.Ordinal);
        Assert.Contains($"{visible}=visible-value", result.Output, StringComparison.Ordinal);
        Assert.Contains("PATH=/", result.Output, StringComparison.Ordinal); // PATH survives, so ordinary commands still resolve
    }

    [Fact]
    public async Task The_host_process_keeps_its_own_variables()
    {
        // the scrub is applied to the child's copy only
        var name = Plant($"QHTEST_{Guid.NewGuid():N}_TOKEN", "still-here");

        await new ProcessShellExecutor().ExecuteAsync(new BeanCode.Harness.Core.Tools.ShellExecutionRequest("true", _ws.Root), CancellationToken.None);

        Assert.Equal("still-here", Environment.GetEnvironmentVariable(name));
    }
}