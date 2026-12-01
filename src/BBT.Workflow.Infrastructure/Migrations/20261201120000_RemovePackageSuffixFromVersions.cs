using BBT.Workflow.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BBT.Workflow.Migrations
{
    /// <summary>
    /// Data migration: rewrites every stored version from the retired package-stamped form
    /// <c>MAJOR.MINOR.PATCH[-PRERELEASE]-pkg.PKG_VERSION+PKG_NAME</c> to the plain
    /// <c>MAJOR.MINOR.PATCH[-PRERELEASE]</c> the runtime now understands.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The rule is a pure function of the stored string: everything from <c>-pkg.</c> on, and any
    /// <c>+metadata</c>, is cut off (<c>1.0.0-pkg.1.17.0+account</c> → <c>1.0.0</c>). Nothing is renumbered,
    /// so the version a package source file or a reference names keeps meaning the same component version,
    /// and no schema needs another schema's rows to convert.
    /// </para>
    /// <para>
    /// Several package builds of one artifact (<c>1.0.0-pkg.1.17.0</c>, <c>1.0.0-pkg.1.18.0</c>) collapse onto
    /// one version. They stay as separate <c>InstancesData</c> rows of that version, renumbered through
    /// <c>VersionNo</c> in their old order (a bare row first, then by package version). Version lookups
    /// read the highest <c>VersionNo</c> of a version, so <c>1.0.0</c> keeps resolving to what it resolved
    /// to before: the newest build. What changes is an instance whose <c>FlowVersion</c> pinned an OLDER
    /// build of an artifact that was later re-shipped with a different body: it now runs the newest one.
    /// </para>
    /// <para>
    /// Touched: <c>InstancesData.Version</c>/<c>VersionNo</c>, <c>Instances.FlowVersion</c>,
    /// <c>InstancesCorrelations.SubFlowVersion</c>, <c>AgentSessions.AgentVersion</c>,
    /// <c>InstanceAgentRuns.AgentVersion</c> and, in the <c>sys_*</c> schemas only, package-stamped
    /// versions written inside a stored body (a reference's <c>version</c>, a default-version pointer).
    /// <c>DataHash</c> of such a rewritten body is left as it was. <c>ModifiedAt</c> is not stamped: nothing
    /// about the instance changed.
    /// </para>
    /// <para>
    /// Runs once per schema inside the migration transaction and is idempotent (every statement selects
    /// only rows that still carry the old form). Table names are unqualified because
    /// <c>MultiSchemaNpgsqlMigrationsSqlGenerator</c> prepends <c>SET search_path</c> for the target
    /// schema. There is no way back: the package version is discarded. Stop the runtime before
    /// migrating — a host from before this change cannot read the converted rows as it did, and a queued
    /// job that carries an old version string no longer names a stored version.
    /// </para>
    /// </remarks>
    [DbContext(typeof(WorkflowDbContext))]
    [Migration("20261201120000_RemovePackageSuffixFromVersions")]
    public partial class RemovePackageSuffixFromVersions : Migration
    {
        // Cuts "-pkg.…" and any "+metadata" off a version column.
        private const string Strip =
            """regexp_replace(regexp_replace({0}, '-pkg\..*$', ''), '\+.*$', '')""";

        private const string Carries = """({0} LIKE '%-pkg.%' OR {0} LIKE '%+%')""";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            var version = string.Format(Strip, "d.\"Version\"");

            // 1) InstancesData — phase one: give every row of an affected instance its new Version and a
            //    NEGATIVE ordinal. The unique index (InstanceId, Version, VersionNo) is checked row by
            //    row, so writing the final ordinals directly could collide with a row not yet rewritten.
            migrationBuilder.Sql($"""
                                  WITH affected AS (
                                      SELECT DISTINCT "InstanceId"
                                      FROM "InstancesData"
                                      WHERE {string.Format(Carries, "\"Version\"")}
                                  ),
                                  ranked AS (
                                      SELECT d."Id",
                                             {version} AS new_version,
                                             row_number() OVER (
                                                 PARTITION BY d."InstanceId", {version}
                                                 ORDER BY
                                                     string_to_array(substring(d."Version" from '-pkg\.(\d+(?:\.\d+)*)'), '.')::bigint[] NULLS FIRST,
                                                     d."Version",
                                                     d."VersionNo") AS new_no
                                      FROM "InstancesData" d
                                      JOIN affected a ON a."InstanceId" = d."InstanceId"
                                  )
                                  UPDATE "InstancesData" t
                                  SET "Version" = r.new_version,
                                      "VersionNo" = -r.new_no
                                  FROM ranked r
                                  WHERE t."Id" = r."Id"
                                    AND (t."Version" <> r.new_version OR t."VersionNo" <> r.new_no);
                                  """);

            //    Phase two: flip the ordinals to their final, positive values.
            migrationBuilder.Sql("""
                                 UPDATE "InstancesData"
                                 SET "VersionNo" = -"VersionNo"
                                 WHERE "VersionNo" < 0;
                                 """);

            // 2) The version an instance, a correlation and an agent run are pinned to.
            StripColumn(migrationBuilder, "Instances", "FlowVersion");
            StripColumn(migrationBuilder, "InstancesCorrelations", "SubFlowVersion");
            StripColumn(migrationBuilder, "AgentSessions", "AgentVersion");
            StripColumn(migrationBuilder, "InstanceAgentRuns", "AgentVersion");

            // 3) Component bodies and default-version pointers (system schemas only): a package-stamped
            //    version written INSIDE a stored document would name nothing after step 1.
            migrationBuilder.Sql("""
                                 DO $$
                                 BEGIN
                                     IF current_schema() ~ '(^|_)sys_' THEN
                                         UPDATE "InstancesData"
                                         SET "Data" = regexp_replace(
                                                 "Data"::text,
                                                 '(\d+\.\d+\.\d+(?:-(?!pkg\.)[0-9A-Za-z]+(?:\.[0-9A-Za-z]+)*)?)-pkg\.\d+(?:\.\d+)*(?:\+[0-9A-Za-z.\-]+)*',
                                                 '\1',
                                                 'g')::jsonb
                                         WHERE "Data"::text LIKE '%-pkg.%';
                                     END IF;
                                 END
                                 $$;
                                 """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Intentionally a no-op: the package version and build metadata Up discards are not kept
            // anywhere, so the old spellings cannot be rebuilt.
        }

        private static void StripColumn(MigrationBuilder migrationBuilder, string table, string column)
        {
            var quoted = $"\"{column}\"";
            migrationBuilder.Sql($"""
                                  UPDATE "{table}"
                                  SET {quoted} = {string.Format(Strip, quoted)}
                                  WHERE {quoted} IS NOT NULL AND {string.Format(Carries, quoted)};
                                  """);
        }
    }
}
