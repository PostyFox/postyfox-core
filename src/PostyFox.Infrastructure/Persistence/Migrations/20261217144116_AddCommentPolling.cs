using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PostyFox.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261217144116_AddCommentPolling : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>(
            name: "CommentsError",
            table: "post_targets",
            type: "character varying(1000)",
            maxLength: 1000,
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "CommentsNextPollAt",
            table: "post_targets",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.AddColumn<DateTimeOffset>(
            name: "DeliveredAt",
            table: "post_targets",
            type: "timestamp with time zone",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "post_target_comments",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                PostTargetId = table.Column<Guid>(type: "uuid", nullable: false),
                ExternalId = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                AuthorName = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                AuthorUrl = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                Text = table.Column<string>(type: "text", nullable: false),
                Url = table.Column<string>(type: "character varying(2048)", maxLength: 2048, nullable: true),
                PostedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                FetchedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_post_target_comments", x => x.Id);
                table.ForeignKey(
                    name: "FK_post_target_comments_post_targets_PostTargetId",
                    column: x => x.PostTargetId,
                    principalTable: "post_targets",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateIndex(
            name: "IX_post_targets_CommentsNextPollAt",
            table: "post_targets",
            column: "CommentsNextPollAt");

        migrationBuilder.CreateIndex(
            name: "IX_post_target_comments_PostTargetId_ExternalId",
            table: "post_target_comments",
            columns: new[] { "PostTargetId", "ExternalId" },
            unique: true);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "post_target_comments");

        migrationBuilder.DropIndex(
            name: "IX_post_targets_CommentsNextPollAt",
            table: "post_targets");

        migrationBuilder.DropColumn(
            name: "CommentsError",
            table: "post_targets");

        migrationBuilder.DropColumn(
            name: "CommentsNextPollAt",
            table: "post_targets");

        migrationBuilder.DropColumn(
            name: "DeliveredAt",
            table: "post_targets");
    }
}
