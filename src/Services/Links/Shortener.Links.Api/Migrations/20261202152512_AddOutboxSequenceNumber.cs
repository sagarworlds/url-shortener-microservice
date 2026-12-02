using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

#nullable disable

namespace Shortener.Links.Api.Migrations
{
    /// <inheritdoc />
    public partial class AddOutboxSequenceNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_DispatchedAt",
                table: "outbox_messages");

            migrationBuilder.AddColumn<long>(
                name: "SequenceNumber",
                table: "outbox_messages",
                type: "bigint",
                nullable: false,
                defaultValue: 0L)
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_DispatchedAt_SequenceNumber",
                table: "outbox_messages",
                columns: new[] { "DispatchedAt", "SequenceNumber" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_outbox_messages_DispatchedAt_SequenceNumber",
                table: "outbox_messages");

            migrationBuilder.DropColumn(
                name: "SequenceNumber",
                table: "outbox_messages");

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_DispatchedAt",
                table: "outbox_messages",
                column: "DispatchedAt");
        }
    }
}
