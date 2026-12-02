using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PostyFox.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261202152702_AddPostSequences : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>(
            name: "DraftSequenceId",
            table: "posts",
            type: "uuid",
            nullable: true);

        migrationBuilder.AddColumn<Guid>(
            name: "ParentPostId",
            table: "posts",
            type: "uuid",
            nullable: true);

        migrationBuilder.CreateTable(
            name: "post_follow_ups",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                ParentPostId = table.Column<Guid>(type: "uuid", nullable: false),
                StepJson = table.Column<string>(type: "text", nullable: false),
                Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                NextRunAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                RunCount = table.Column<int>(type: "integer", nullable: false),
                LastPostId = table.Column<Guid>(type: "uuid", nullable: true),
                Error = table.Column<string>(type: "text", nullable: true),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_post_follow_ups", x => x.Id);
                table.ForeignKey(
                    name: "FK_post_follow_ups_posts_ParentPostId",
                    column: x => x.ParentPostId,
                    principalTable: "posts",
                    principalColumn: "Id",
                    onDelete: ReferentialAction.Cascade);
            });

        migrationBuilder.CreateTable(
            name: "sequences",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<string>(type: "text", nullable: false),
                Name = table.Column<string>(type: "text", nullable: false),
                StepsJson = table.Column<string>(type: "text", nullable: false),
                CreatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                UpdatedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_sequences", x => x.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_posts_ParentPostId",
            table: "posts",
            column: "ParentPostId");

        migrationBuilder.CreateIndex(
            name: "IX_post_follow_ups_ParentPostId",
            table: "post_follow_ups",
            column: "ParentPostId");

        migrationBuilder.CreateIndex(
            name: "IX_post_follow_ups_Status",
            table: "post_follow_ups",
            column: "Status");

        migrationBuilder.CreateIndex(
            name: "IX_sequences_UserId",
            table: "sequences",
            column: "UserId");

        migrationBuilder.AddForeignKey(
            name: "FK_posts_posts_ParentPostId",
            table: "posts",
            column: "ParentPostId",
            principalTable: "posts",
            principalColumn: "Id",
            onDelete: ReferentialAction.SetNull);
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey(
            name: "FK_posts_posts_ParentPostId",
            table: "posts");

        migrationBuilder.DropTable(
            name: "post_follow_ups");

        migrationBuilder.DropTable(
            name: "sequences");

        migrationBuilder.DropIndex(
            name: "IX_posts_ParentPostId",
            table: "posts");

        migrationBuilder.DropColumn(
            name: "DraftSequenceId",
            table: "posts");

        migrationBuilder.DropColumn(
            name: "ParentPostId",
            table: "posts");
    }
}
