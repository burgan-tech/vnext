using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BBT.Workflow.Migrations
{
    /// <summary>
    /// Drops 11 unused or subsumed indexes across workflow instance tables (59 physical indexes
    /// per schema down to 48) to reduce write amplification, WAL volume, and enable
    /// HOT updates for <c>ModifiedAt</c>-only instance writes.
    ///
    /// <list type="bullet">
    /// <item>
    /// <description>
    /// <c>IX_InstancesData_InstanceId</c> (physical-only orphan) — recreated by
    /// <c>20251102113835_InstanceData_HistorySequence</c> and never dropped by later
    /// migrations; subsumed by <c>UX_InstancesData_Instance_Version_VersionNo</c> leftmost prefix.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_Instances_Active_LastTouched_Id</c> — no reader remains in code (#1192);
    /// prevented <c>ModifiedAt</c>-only updates (e.g. <c>updateData</c>) from being HOT.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_Instances_LongPollAckToken</c> — never used in any SQL <c>WHERE</c> predicate;
    /// only written and projected from rows already loaded by PK/Key.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_Instances_HasActiveIncident</c> — never used in any SQL <c>WHERE</c> predicate;
    /// read only from already-selected rows or fingerprint projections.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_Instances_CurrentState_Status</c> — its dedicated repository counters
    /// (<c>CountByStateAsync</c>, <c>CountByStatusAsync</c>, <c>GetFaultStateCountsAsync</c>)
    /// have zero callers; both key columns mutate on every hop.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_Instances_Active_Key</c> — redundant with full <c>IX_Instances_Key</c>;
    /// <c>Status IN ('A','B')</c> queries cannot use the <c>Status = 'A'</c> partial index
    /// anyway, while Busy flips (<c>A -> B -> A</c>) constantly churn index entries.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_InstancesCorrelations_ActiveBlockingSubFlow</c> — strict subset of
    /// <c>IX_InstancesCorrelations_ActiveByParent_Covering</c>, which includes <c>SubFlowType</c>
    /// and serves the same <c>IsCompleted = false AND SubFlowType = 'S'</c> queries index-only.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_InstanceJobs_Active_Flow_CreatedAt</c> and <c>IX_InstanceJobs_Active_Domain_CreatedAt</c> —
    /// their repository methods (<c>GetActiveByFlow[Paged]Async</c>, <c>GetActiveByDomainAsync</c>)
    /// have zero callers.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_InstanceAgentToolCalls_InstanceId</c> and <c>IX_InstanceAgentDecisions_InstanceId</c> —
    /// neither has a FK or query predicate on <c>InstanceId</c>; all reads key on <c>RunId</c>.
    /// </description>
    /// </item>
    /// <item>
    /// <description>
    /// <c>IX_InstanceJobs_JobId</c> (model-only) — declared unique in the model, but physically gone
    /// since <c>20251126135848_Added_BackgroundJobAndChangeDateTime</c> replaced the <c>JobId</c>
    /// column (the index went with the dropped column and was never recreated). Its only reader,
    /// <c>FindByJobIdAsReadOnlyAsync</c>, has zero callers, so the model is aligned to the database
    /// instead of rebuilding it. Dropped with <c>IF EXISTS</c>: a schema created from the model
    /// rather than through the migration history is the only place it can exist.
    /// </description>
    /// </item>
    /// </list>
    ///
    /// <para>
    /// <c>IX_InstanceTransitions_Incomplete</c> was a candidate and is deliberately kept. Measured on
    /// 1M instances / 3M transitions (local Postgres, pgbench, 8 clients, 30 s, three alternated rounds):
    /// hop throughput with and without it is within noise (about 1000-1150 TPS either way), while without
    /// it <c>FailOpenAsync</c> on an instance with 500 records rose from about 0.1 ms to 5-50 ms, because
    /// the unfiltered journal index has to visit every record to find the open ones.
    /// </para>
    ///
    /// <para>
    /// CONCURRENTLY is not used because the multi-schema migrator runs each migration inside
    /// its own transaction; <c>DROP INDEX</c> takes a brief lock per schema.
    /// </para>
    /// </summary>
    public partial class DropUnusedInstanceIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_InstancesCorrelations_ActiveBlockingSubFlow",
                schema: "public",
                table: "InstancesCorrelations");

            migrationBuilder.DropIndex(
                name: "IX_Instances_Active_Key",
                schema: "public",
                table: "Instances");

            migrationBuilder.DropIndex(
                name: "IX_Instances_Active_LastTouched_Id",
                schema: "public",
                table: "Instances");

            migrationBuilder.DropIndex(
                name: "IX_Instances_CurrentState_Status",
                schema: "public",
                table: "Instances");

            migrationBuilder.DropIndex(
                name: "IX_Instances_HasActiveIncident",
                schema: "public",
                table: "Instances");

            migrationBuilder.DropIndex(
                name: "IX_Instances_LongPollAckToken",
                schema: "public",
                table: "Instances");

            migrationBuilder.DropIndex(
                name: "IX_InstanceJobs_Active_Domain_CreatedAt",
                schema: "public",
                table: "InstanceJobs");

            migrationBuilder.DropIndex(
                name: "IX_InstanceJobs_Active_Flow_CreatedAt",
                schema: "public",
                table: "InstanceJobs");

            migrationBuilder.DropIndex(
                name: "IX_InstanceAgentToolCalls_InstanceId",
                schema: "public",
                table: "InstanceAgentToolCalls");

            migrationBuilder.DropIndex(
                name: "IX_InstanceAgentDecisions_InstanceId",
                schema: "public",
                table: "InstanceAgentDecisions");

            // Physical-only orphan index recreated by 20251102113835_InstanceData_HistorySequence and
            // absent from the EF Core model snapshot (overwritten by UX_InstancesData_Instance_IsLatest).
            // Unqualified SQL so MultiSchemaNpgsqlMigrationsSqlGenerator prepends SET search_path.
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_InstancesData_InstanceId";""");

            // Model-only index: absent wherever the migration history ran (see the summary), so a
            // structured DropIndex would fail there. Not recreated in Down for the same reason.
            migrationBuilder.Sql("""DROP INDEX IF EXISTS "IX_InstanceJobs_JobId";""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_InstancesCorrelations_ActiveBlockingSubFlow",
                schema: "public",
                table: "InstancesCorrelations",
                column: "ParentInstanceId",
                filter: "\"IsCompleted\" = false AND \"SubFlowType\" = 'S'");

            migrationBuilder.CreateIndex(
                name: "IX_Instances_Active_Key",
                schema: "public",
                table: "Instances",
                column: "Key",
                filter: "\"Status\" = 'A'");

            migrationBuilder.CreateIndex(
                name: "IX_Instances_Active_LastTouched_Id",
                schema: "public",
                table: "Instances",
                columns: new[] { "LastTouchedAt", "Id" },
                filter: "\"Status\" = 'A'");

            migrationBuilder.CreateIndex(
                name: "IX_Instances_CurrentState_Status",
                schema: "public",
                table: "Instances",
                columns: new[] { "CurrentState", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_Instances_HasActiveIncident",
                schema: "public",
                table: "Instances",
                column: "HasActiveIncident",
                filter: "\"HasActiveIncident\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_Instances_LongPollAckToken",
                schema: "public",
                table: "Instances",
                column: "LongPollAckToken",
                filter: "\"LongPollAckToken\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_InstanceJobs_Active_Domain_CreatedAt",
                schema: "public",
                table: "InstanceJobs",
                columns: new[] { "Domain", "CreatedAt" },
                filter: "\"IsActive\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_InstanceJobs_Active_Flow_CreatedAt",
                schema: "public",
                table: "InstanceJobs",
                columns: new[] { "FlowName", "CreatedAt" },
                filter: "\"IsActive\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_InstanceAgentToolCalls_InstanceId",
                schema: "public",
                table: "InstanceAgentToolCalls",
                column: "InstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_InstanceAgentDecisions_InstanceId",
                schema: "public",
                table: "InstanceAgentDecisions",
                column: "InstanceId");

            migrationBuilder.Sql(
                """CREATE INDEX IF NOT EXISTS "IX_InstancesData_InstanceId" ON "InstancesData" ("InstanceId");""");
        }
    }
}
