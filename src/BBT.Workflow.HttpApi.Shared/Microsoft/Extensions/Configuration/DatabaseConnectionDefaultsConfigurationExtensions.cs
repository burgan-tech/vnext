using Npgsql;

namespace Microsoft.Extensions.Configuration;

/// <summary>
/// Normalises the PostgreSQL connection strings of a host before any service reads them.
/// <para>
/// It adds <c>Application Name</c>, taken from <c>OTEL_SERVICE_NAME</c>, <c>DAPR_APP_ID</c> or the
/// given fallback, so <c>pg_stat_activity</c> (and PgBouncer's <c>SHOW CLIENTS</c>) shows which host
/// owns a connection; with an empty <c>application_name</c> nobody could tell. A name already present in
/// the connection string wins.
/// </para>
/// <para>
/// It also adds <c>GSS Encryption Mode=Disable</c>. Npgsql's default is <c>Prefer</c>, which calls
/// GSSAPI for every new physical connection. On the Alpine images MIT krb5 resolves the server name
/// through musl's <c>gethostbyname2</c>, which is not thread-safe, so two connections opening at the
/// same time can crash the process with SIGSEGV (exit 139, nothing logged; vnext#1294). The runtime
/// does not use Kerberos, so the probe is switched off. A mode written in the connection string wins:
/// a deployment that needs GSS encryption states <c>GSS Encryption Mode=Prefer</c> or <c>Require</c>.
/// Nothing else in the string is changed.
/// </para>
/// <para>
/// A host may also name a <b>connection role</b> (<see cref="InboxRole"/>, <see cref="OutboxRole"/>,
/// <see cref="MigratorRole"/>). When <c>ConnectionStrings:&lt;role&gt;</c> is set — in the shared Vault
/// secret or any other source — it replaces <c>ConnectionStrings:Default</c> for that process only, so
/// every consumer of <c>Default</c> (DbContexts, the Postgres lock provider, the attribute index, health
/// checks) uses the same string and one unit of work never mixes two connection strings. Without the
/// role key the host uses <c>ConnectionStrings:Default</c>, as before. <c>ConnectionStrings:Domains:*</c>
/// entries are not affected.
/// </para>
/// <para>
/// Pool sizing is deliberately left to the connection string and the deployment: in production the
/// hosts connect through PgBouncer, which owns the server-side connection limit, so a client-side
/// default here would only second-guess it.
/// </para>
/// </summary>
public static class DatabaseConnectionDefaultsConfigurationExtensions
{
    /// <summary>Connection role of the Inbox worker: <c>ConnectionStrings:Inbox</c>.</summary>
    public const string InboxRole = "Inbox";

    /// <summary>Connection role of the Outbox worker: <c>ConnectionStrings:Outbox</c>.</summary>
    public const string OutboxRole = "Outbox";

    /// <summary>Connection role of the DbMigrator: <c>ConnectionStrings:Migrator</c>.</summary>
    public const string MigratorRole = "Migrator";

    private const string DefaultKey = "ConnectionStrings:Default";

    /// <summary>Connection-string keyword of <see cref="NpgsqlConnectionStringBuilder.GssEncryptionMode"/>.</summary>
    private const string GssEncryptionModeKeyword = "GSS Encryption Mode";

    /// <summary>
    /// Resolves the host's connection role (when given), then applies the application name and the GSS
    /// encryption default to <c>ConnectionStrings:Default</c> and every
    /// <c>ConnectionStrings:Domains:*</c> entry and layers the result over the existing sources. Call after every source that may supply a connection string
    /// (secret store included).
    /// </summary>
    /// <param name="configuration">The host's configuration manager.</param>
    /// <param name="fallbackApplicationName">Used when neither OTEL_SERVICE_NAME nor DAPR_APP_ID is set.</param>
    /// <param name="connectionRole">
    /// Optional role key; a non-empty <c>ConnectionStrings:&lt;role&gt;</c> replaces
    /// <c>ConnectionStrings:Default</c> in this process. Null keeps <c>Default</c>.
    /// </param>
    public static IConfigurationManager ApplyDatabaseConnectionDefaults(
        this IConfigurationManager configuration,
        string fallbackApplicationName,
        string? connectionRole = null)
    {
        var applicationName = FirstNonEmpty(
            configuration["OTEL_SERVICE_NAME"],
            configuration["DAPR_APP_ID"],
            fallbackApplicationName);

        var overrides = new Dictionary<string, string?>();
        NormaliseDefault();
        foreach (var entry in configuration.GetSection("ConnectionStrings:Domains").GetChildren())
        {
            Normalise(entry.Path);
        }

        if (overrides.Count > 0)
        {
            configuration.AddInMemoryCollection(overrides);
        }

        return configuration;

        void NormaliseDefault()
        {
            var roleValue = string.IsNullOrWhiteSpace(connectionRole)
                ? null
                : configuration[$"ConnectionStrings:{connectionRole}"];

            if (string.IsNullOrWhiteSpace(roleValue))
            {
                Normalise(DefaultKey);
                return;
            }

            // The role's string wins for the whole process; an explicit Application Name or GSS mode in it is kept.
            overrides[DefaultKey] = Apply(roleValue, applicationName);
        }

        void Normalise(string key)
        {
            var raw = configuration[key];
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            var normalised = Apply(raw, applicationName);
            if (!string.Equals(normalised, raw, StringComparison.Ordinal))
            {
                overrides[key] = normalised;
            }
        }
    }

    /// <summary>
    /// Adds the application name and <c>GSS Encryption Mode=Disable</c> to one connection string, each
    /// only when the string does not already state it.
    /// </summary>
    /// <param name="connectionString">The connection string as configured.</param>
    /// <param name="applicationName">The name to add; null or blank adds none.</param>
    /// <returns>The normalised string, or the input itself when nothing had to be added.</returns>
    public static string Apply(string connectionString, string? applicationName)
    {
        NpgsqlConnectionStringBuilder builder;
        try
        {
            builder = new NpgsqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException)
        {
            // Not a connection string this step understands: leave it to the provider to reject.
            return connectionString;
        }

        var changed = false;

        if (string.IsNullOrWhiteSpace(builder.ApplicationName) && !string.IsNullOrWhiteSpace(applicationName))
        {
            builder.ApplicationName = applicationName;
            changed = true;
        }

        // Only an absent keyword is filled in: an explicit Prefer or Require is a deployment's decision.
        if (!States(builder, GssEncryptionModeKeyword))
        {
            builder.GssEncryptionMode = GssEncryptionMode.Disable;
            changed = true;
        }

        return changed ? builder.ConnectionString : connectionString;
    }

    /// <summary>
    /// Whether the connection string itself wrote the keyword. <c>Keys</c> lists only the keywords that
    /// were stated, under their canonical spelling; <c>ContainsKey</c> answers true for every keyword
    /// Npgsql knows, stated or not, so it cannot tell an explicit default from an absent one.
    /// </summary>
    private static bool States(NpgsqlConnectionStringBuilder builder, string canonicalKeyword) =>
        builder.Keys.Cast<string>().Contains(canonicalKeyword, StringComparer.OrdinalIgnoreCase);

    private static string FirstNonEmpty(params string?[] values) =>
        values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? string.Empty;
}
