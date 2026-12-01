using System;
using BBT.Workflow.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BBT.Workflow.Migrations
{
    /// <summary>
    /// Adds <c>Instances.ParkedAt</c>, the parked marker of a Busy instance (vnext#1259). An owner's hop that comes to
    /// rest Busy with no owner left — a state whose transitions are all automatic, or a Busy-subtype state — sets it;
    /// every write that acquires or changes the status clears it. A SubProcess wake takes a Busy parent over only when
    /// the marker is there, so it never runs beside a hop that owns the parent.
    ///
    /// <para>
    /// Nullable, no default, no index (only ever read and written by primary key, set-based). Purely additive: a runtime
    /// from before this change ignores it, and an instance parked before the upgrade simply carries no marker until its
    /// next rest.
    /// </para>
    /// </summary>
    [DbContext(typeof(WorkflowDbContext))]
    [Migration("20261130120000_AddInstanceParkedMarker")]
    public partial class AddInstanceParkedMarker : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ParkedAt",
                schema: "public",
                table: "Instances",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ParkedAt",
                schema: "public",
                table: "Instances");
        }
    }
}
