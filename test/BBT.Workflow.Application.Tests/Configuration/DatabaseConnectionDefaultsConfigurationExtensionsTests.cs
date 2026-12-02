using System.Collections.Generic;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Shouldly;
using Xunit;

namespace BBT.Workflow.Application.Tests.Configuration;

/// <summary>
/// The host-level connection-string normalisation: an optional connection role
/// (<c>ConnectionStrings:&lt;role&gt;</c>) replaces Default for the process, the application name and
/// <c>GSS Encryption Mode=Disable</c> are added when missing, and nothing else in the connection string
/// changes.
/// </summary>
public class DatabaseConnectionDefaultsConfigurationExtensionsTests
{
    private const string Plain = "Host=localhost;Port=5432;Database=vNext_Contract;Username=postgres;Password=secret";

    [Fact]
    public void Apply_AddsTheApplicationNameAndDisablesGss_AndChangesNothingElse()
    {
        var result = new NpgsqlConnectionStringBuilder(
            DatabaseConnectionDefaultsConfigurationExtensions.Apply(Plain, "vnext-orchestration"));

        result.ApplicationName.ShouldBe("vnext-orchestration");
        result.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        WithoutAddedDefaults(result).ShouldBe(new NpgsqlConnectionStringBuilder(Plain).ConnectionString);
    }

    [Fact]
    public void Apply_KeepsTheConnectionStringUntouched_WhenItAlreadyStatesBoth()
    {
        var explicitString = Plain + ";Application Name=from-helm;Maximum Pool Size=7;GSS Encryption Mode=Disable";

        DatabaseConnectionDefaultsConfigurationExtensions.Apply(explicitString, "vnext-orchestration")
            .ShouldBe(explicitString);
    }

    [Fact]
    public void Apply_DisablesGss_WhenTheStringAlreadyNamesTheApplication()
    {
        // vnext#1294: the GSS default must not depend on the application-name branch.
        var result = new NpgsqlConnectionStringBuilder(
            DatabaseConnectionDefaultsConfigurationExtensions.Apply(
                Plain + ";Application Name=from-helm;Maximum Pool Size=7", "vnext-orchestration"));

        result.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        result.ApplicationName.ShouldBe("from-helm");
        result.MaxPoolSize.ShouldBe(7);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void Apply_DisablesGss_WhenThereIsNoApplicationNameToAdd(string? applicationName)
    {
        var result = new NpgsqlConnectionStringBuilder(
            DatabaseConnectionDefaultsConfigurationExtensions.Apply(Plain, applicationName));

        result.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        result.ApplicationName.ShouldBeNull();
    }

    [Theory]
    [InlineData("GSS Encryption Mode=Prefer", GssEncryptionMode.Prefer)]
    [InlineData("GSS Encryption Mode=Require", GssEncryptionMode.Require)]
    [InlineData("gss encryption mode=prefer", GssEncryptionMode.Prefer)]
    [InlineData("GssEncryptionMode=Require", GssEncryptionMode.Require)]
    public void Apply_KeepsAGssModeWrittenInTheConnectionString(string keyword, GssEncryptionMode expected)
    {
        // A deployment that really uses Kerberos states the mode; the default must not override it.
        var result = new NpgsqlConnectionStringBuilder(
            DatabaseConnectionDefaultsConfigurationExtensions.Apply(Plain + ";" + keyword, "vnext-orchestration"));

        result.GssEncryptionMode.ShouldBe(expected);
    }

    [Fact]
    public void Apply_KeepsAStringItCannotParse()
    {
        const string unparseable = "this is not a connection string";

        DatabaseConnectionDefaultsConfigurationExtensions.Apply(unparseable, "vnext-orchestration")
            .ShouldBe(unparseable);
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_RewritesDefaultAndDomainStrings_PreferringTheServiceName()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Plain,
            ["ConnectionStrings:Domains:sales"] = Plain.Replace("vNext_Contract", "vNext_Sales"),
            ["OTEL_SERVICE_NAME"] = "vnext-contract-app",
            ["DAPR_APP_ID"] = "ignored-because-otel-wins",
        });

        configuration.ApplyDatabaseConnectionDefaults("fallback");

        var main = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default"));
        main.ApplicationName.ShouldBe("vnext-contract-app");
        main.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        WithoutAddedDefaults(main).ShouldBe(new NpgsqlConnectionStringBuilder(Plain).ConnectionString);
        var sales = new NpgsqlConnectionStringBuilder(configuration["ConnectionStrings:Domains:sales"]);
        sales.Database.ShouldBe("vNext_Sales");
        sales.ApplicationName.ShouldBe("vnext-contract-app");
        sales.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_WithoutAConnectionString_IsANoOp()
    {
        var configuration = new ConfigurationManager();

        configuration.ApplyDatabaseConnectionDefaults("fallback");

        configuration.GetConnectionString("Default").ShouldBeNull();
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_RoleKeySet_ReplacesDefaultForThisProcess()
    {
        var configuration = Shared(inbox: Plain.Replace("Username=postgres", "Username=vnext_inbox"));

        configuration.ApplyDatabaseConnectionDefaults(
            "vnext-worker-inbox", DatabaseConnectionDefaultsConfigurationExtensions.InboxRole);

        var main = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default"));
        main.Username.ShouldBe("vnext_inbox");
        main.ApplicationName.ShouldBe("vnext-worker-inbox");
        main.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
        // Co-hosted domain databases are not part of the role override.
        new NpgsqlConnectionStringBuilder(configuration["ConnectionStrings:Domains:sales"]).Username.ShouldBe("postgres");
    }

    [Theory]
    [InlineData(DatabaseConnectionDefaultsConfigurationExtensions.OutboxRole)]
    [InlineData(DatabaseConnectionDefaultsConfigurationExtensions.MigratorRole)]
    [InlineData(null)]
    public void ApplyDatabaseConnectionDefaults_RoleKeyMissing_FallsBackToDefault(string? role)
    {
        // Only Inbox has its own key: every other role (and the role-less orchestration) keeps Default.
        var configuration = Shared(inbox: Plain.Replace("Username=postgres", "Username=vnext_inbox"));

        configuration.ApplyDatabaseConnectionDefaults("vnext-host", role);

        new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default")).Username.ShouldBe("postgres");
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_BlankRoleKey_FallsBackToDefault()
    {
        var configuration = Shared(inbox: "  ");

        configuration.ApplyDatabaseConnectionDefaults(
            "vnext-worker-inbox", DatabaseConnectionDefaultsConfigurationExtensions.InboxRole);

        new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default")).Username.ShouldBe("postgres");
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_RoleKeyWithoutDefault_UsesTheRoleKey()
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Migrator"] = Plain.Replace("Username=postgres", "Username=vnext_ddl"),
        });

        configuration.ApplyDatabaseConnectionDefaults(
            "vnext-db-migrator", DatabaseConnectionDefaultsConfigurationExtensions.MigratorRole);

        new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default")).Username.ShouldBe("vnext_ddl");
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_RoleKeyFromALaterSource_WinsOverAnEarlierDefault()
    {
        // Mirrors the hosts: appsettings/env supply Default, the Vault secret store is added afterwards.
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Plain,
        });
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Plain.Replace("Username=postgres", "Username=vault_default"),
            ["ConnectionStrings:Outbox"] = Plain + ";Maximum Pool Size=200;Application Name=outbox-explicit",
        });

        configuration.ApplyDatabaseConnectionDefaults(
            "vnext-worker-outbox", DatabaseConnectionDefaultsConfigurationExtensions.OutboxRole);

        var main = new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default"));
        main.MaxPoolSize.ShouldBe(200);
        main.ApplicationName.ShouldBe("outbox-explicit");
        // The role string named the application, so only the GSS default was left to add.
        main.GssEncryptionMode.ShouldBe(GssEncryptionMode.Disable);
    }

    [Fact]
    public void ApplyDatabaseConnectionDefaults_RoleKeyStatingAGssMode_KeepsIt()
    {
        var configuration = Shared(inbox: Plain + ";GSS Encryption Mode=Require");

        configuration.ApplyDatabaseConnectionDefaults(
            "vnext-worker-inbox", DatabaseConnectionDefaultsConfigurationExtensions.InboxRole);

        new NpgsqlConnectionStringBuilder(configuration.GetConnectionString("Default"))
            .GssEncryptionMode.ShouldBe(GssEncryptionMode.Require);
    }

    private static ConfigurationManager Shared(string inbox)
    {
        var configuration = new ConfigurationManager();
        configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:Default"] = Plain,
            ["ConnectionStrings:Inbox"] = inbox,
            ["ConnectionStrings:Domains:sales"] = Plain.Replace("vNext_Contract", "vNext_Sales"),
        });
        return configuration;
    }

    /// <summary>The connection string with the two added keywords removed, normalised for comparison.</summary>
    private static string WithoutAddedDefaults(NpgsqlConnectionStringBuilder builder)
    {
        var copy = new NpgsqlConnectionStringBuilder(builder.ConnectionString) { ApplicationName = null };
        copy.Remove("GSS Encryption Mode");
        return copy.ConnectionString;
    }
}
