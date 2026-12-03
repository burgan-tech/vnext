using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BBT.Workflow.Migrations
{
    /// <summary>
    /// Instance data version on the instance row (single-commit hop, Phase 5A): <c>InstancesData."VersionNo"</c>
    /// (an ordinal within one version string) becomes <c>"Sequence"</c> — the per-instance write order 1, 2, 3 … across
    /// every version — next to new numeric <c>"Major"</c>/<c>"Minor"</c>/<c>"Patch"</c>; <c>Instances</c> gets the head's
    /// <c>"DataMajor"</c>/<c>"DataMinor"</c>/<c>"DataPatch"</c>/<c>"DataSequence"</c> (no index). The unique
    /// (InstanceId, Version, VersionNo) index and the plain InstanceId index an older migration left behind are
    /// replaced by the unique (InstanceId, Sequence) INCLUDE (Major, Minor, Patch).
    /// </summary>
    /// <remarks>
    /// <para>
    /// Every statement is idempotent (IF [NOT] EXISTS, IS DISTINCT FROM guards), so a schema that failed half way can
    /// run it again. Table names are unqualified: <c>MultiSchemaNpgsqlMigrationsSqlGenerator</c> prepends the target
    /// schema's <c>SET search_path</c> and the migration runs once per schema, inside EF's migration transaction.
    /// </para>
    /// <para>
    /// <c>UX_InstancesData_Instance_IsLatest</c> is NOT rebuilt: PostgreSQL carries the renamed column inside the
    /// existing index (its INCLUDE list now reads Sequence), the partial GIN and the x-indexed generated columns
    /// reference neither renamed nor new columns.
    /// </para>
    /// <para>
    /// Renumbering order (per instance): <c>EnteredAt</c> — stamped when the write service built the row, inside the
    /// write that held the instance row lock until its commit, so it is the write order — then, for rows with the same
    /// timestamp only, the version comparer's order: numeric MAJOR, MINOR, PATCH (a version without them first), a
    /// pre-release below its release, the version text, the old line ordinal, the row id. The old unique index is
    /// dropped before the renumbering: its row-by-row checks would collide half way through the UPDATE.
    /// </para>
    /// <para>
    /// Rolling deploys: runtime code older than this migration writes <c>"VersionNo"</c> and fails once it ran — do
    /// not run old and new hosts against one migrated schema.
    /// </para>
    /// </remarks>
    public partial class InstanceDataSequenceAndHeadVersion : Migration
    {
        // The same rule as InstanceDataVersionNumbers (pinned by InstanceDataSequenceMigrationTests).
        internal const string VersionNumbersPattern = "^([0-9]{1,9})\\.([0-9]{1,9})\\.([0-9]{1,9})($|[-+])";

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                "ALTER TABLE \"InstancesData\" " +
                "ADD COLUMN IF NOT EXISTS \"Major\" integer, " +
                "ADD COLUMN IF NOT EXISTS \"Minor\" integer, " +
                "ADD COLUMN IF NOT EXISTS \"Patch\" integer;");

            migrationBuilder.Sql(
                "ALTER TABLE \"Instances\" " +
                "ADD COLUMN IF NOT EXISTS \"DataMajor\" integer, " +
                "ADD COLUMN IF NOT EXISTS \"DataMinor\" integer, " +
                "ADD COLUMN IF NOT EXISTS \"DataPatch\" integer, " +
                "ADD COLUMN IF NOT EXISTS \"DataSequence\" bigint;");

            migrationBuilder.Sql(
                "DO $$ BEGIN " +
                "IF EXISTS (SELECT 1 FROM information_schema.columns WHERE table_schema = current_schema() " +
                "AND table_name = 'InstancesData' AND column_name = 'VersionNo') THEN " +
                "ALTER TABLE \"InstancesData\" RENAME COLUMN \"VersionNo\" TO \"Sequence\"; " +
                "END IF; END $$;");

            migrationBuilder.Sql("DROP INDEX IF EXISTS \"UX_InstancesData_Instance_Version_VersionNo\";");
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"IX_InstancesData_InstanceId\";");

            // One pass over InstancesData: numeric parts and the per-instance sequence together (one row rewrite,
            // not two). Rows already carrying the target values are not touched, which makes a re-run a no-op.
            migrationBuilder.Sql(
                "WITH parsed AS (" +
                $"SELECT \"Id\", \"InstanceId\", \"EnteredAt\", \"Version\", \"Sequence\", regexp_match(\"Version\", '{VersionNumbersPattern}') AS m " +
                "FROM \"InstancesData\"), " +
                "numbered AS (" +
                "SELECT \"Id\", (m)[1]::int AS major, (m)[2]::int AS minor, (m)[3]::int AS patch, " +
                "ROW_NUMBER() OVER (PARTITION BY \"InstanceId\" ORDER BY \"EnteredAt\", " +
                "(m)[1]::int NULLS FIRST, (m)[2]::int NULLS FIRST, (m)[3]::int NULLS FIRST, " +
                "(\"Version\" ~ '^[0-9]+\\.[0-9]+\\.[0-9]+-(?!pkg\\.)[A-Za-z]') DESC, " +
                "\"Version\" COLLATE \"C\", \"Sequence\", \"Id\") AS seq " +
                "FROM parsed) " +
                "UPDATE \"InstancesData\" d SET \"Major\" = n.major, \"Minor\" = n.minor, \"Patch\" = n.patch, \"Sequence\" = n.seq " +
                "FROM numbered n WHERE n.\"Id\" = d.\"Id\" AND (" +
                "d.\"Sequence\" IS DISTINCT FROM n.seq OR d.\"Major\" IS DISTINCT FROM n.major " +
                "OR d.\"Minor\" IS DISTINCT FROM n.minor OR d.\"Patch\" IS DISTINCT FROM n.patch);");

            migrationBuilder.Sql(
                "UPDATE \"Instances\" i SET \"DataMajor\" = d.\"Major\", \"DataMinor\" = d.\"Minor\", " +
                "\"DataPatch\" = d.\"Patch\", \"DataSequence\" = d.\"Sequence\" " +
                "FROM \"InstancesData\" d WHERE d.\"InstanceId\" = i.\"Id\" AND d.\"IsLatest\" AND (" +
                "i.\"DataSequence\" IS DISTINCT FROM d.\"Sequence\" OR i.\"DataMajor\" IS DISTINCT FROM d.\"Major\" " +
                "OR i.\"DataMinor\" IS DISTINCT FROM d.\"Minor\" OR i.\"DataPatch\" IS DISTINCT FROM d.\"Patch\");");

            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_InstancesData_Instance_Sequence\" " +
                "ON \"InstancesData\" (\"InstanceId\", \"Sequence\") INCLUDE (\"Major\", \"Minor\", \"Patch\");");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP INDEX IF EXISTS \"UX_InstancesData_Instance_Sequence\";");

            migrationBuilder.Sql(
                "ALTER TABLE \"Instances\" DROP COLUMN IF EXISTS \"DataMajor\", DROP COLUMN IF EXISTS \"DataMinor\", " +
                "DROP COLUMN IF EXISTS \"DataPatch\", DROP COLUMN IF EXISTS \"DataSequence\";");

            // Back to the line-scoped ordinal: 1-based within each (InstanceId, Version), in write order.
            migrationBuilder.Sql(
                "WITH numbered AS (SELECT \"Id\", ROW_NUMBER() OVER (PARTITION BY \"InstanceId\", \"Version\" " +
                "ORDER BY \"Sequence\") AS ordinal FROM \"InstancesData\") " +
                "UPDATE \"InstancesData\" d SET \"Sequence\" = n.ordinal FROM numbered n " +
                "WHERE n.\"Id\" = d.\"Id\" AND d.\"Sequence\" IS DISTINCT FROM n.ordinal;");

            migrationBuilder.Sql(
                "ALTER TABLE \"InstancesData\" DROP COLUMN IF EXISTS \"Major\", DROP COLUMN IF EXISTS \"Minor\", " +
                "DROP COLUMN IF EXISTS \"Patch\";");

            migrationBuilder.Sql("ALTER TABLE \"InstancesData\" RENAME COLUMN \"Sequence\" TO \"VersionNo\";");

            migrationBuilder.Sql(
                "CREATE UNIQUE INDEX IF NOT EXISTS \"UX_InstancesData_Instance_Version_VersionNo\" " +
                "ON \"InstancesData\" (\"InstanceId\", \"Version\", \"VersionNo\");");
        }
    }
}
