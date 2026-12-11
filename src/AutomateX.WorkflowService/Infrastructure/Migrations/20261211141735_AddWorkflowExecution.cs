using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AutomateX.WorkflowService.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkflowExecution : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "WebhookSecretHash",
                table: "Workflows",
                type: "varbinary(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ExecutionRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    TriggerType = table.Column<string>(type: "nvarchar(30)", maxLength: 30, nullable: false),
                    Payload = table.Column<string>(type: "nvarchar(max)", nullable: false),
                    IdempotencyKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: true),
                    Snapshot = table.Column<string>(type: "nvarchar(max)", nullable: true),
                    PublishedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true),
                    ConfirmedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ExecutionRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionRequests_RequestedAt",
                table: "ExecutionRequests",
                column: "RequestedAt",
                filter: "[ConfirmedAt] IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_ExecutionRequests_WorkflowId_IdempotencyKey",
                table: "ExecutionRequests",
                columns: new[] { "WorkflowId", "IdempotencyKey" },
                unique: true,
                filter: "[IdempotencyKey] IS NOT NULL");

            // Requests recorded in Phase 1 are kept. Without a snapshot they are never published.
            migrationBuilder.Sql("""
                INSERT INTO ExecutionRequests (Id, WorkflowId, RequestedBy, RequestedAt, TriggerType, Payload)
                SELECT Id, WorkflowId, RequestedBy, RequestedAt, 'Manual', '{}' FROM ManualExecutionRequests;
                """);
            migrationBuilder.DropTable(name: "ManualExecutionRequests");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ExecutionRequests");

            migrationBuilder.DropColumn(
                name: "WebhookSecretHash",
                table: "Workflows");

            migrationBuilder.CreateTable(
                name: "ManualExecutionRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    RequestedAt = table.Column<DateTimeOffset>(type: "datetimeoffset", nullable: false),
                    RequestedBy = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    WorkflowId = table.Column<Guid>(type: "uniqueidentifier", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManualExecutionRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ManualExecutionRequests_Workflows_WorkflowId",
                        column: x => x.WorkflowId,
                        principalTable: "Workflows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ManualExecutionRequests_WorkflowId",
                table: "ManualExecutionRequests",
                column: "WorkflowId");
        }
    }
}
