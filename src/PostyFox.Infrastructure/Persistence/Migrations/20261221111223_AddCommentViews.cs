using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace PostyFox.Infrastructure.Persistence.Migrations;

/// <inheritdoc />
public partial class _20261221111223_AddCommentViews : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "comment_views",
            columns: table => new
            {
                UserId = table.Column<string>(type: "text", nullable: false),
                ViewerUserId = table.Column<string>(type: "text", nullable: false),
                ViewedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_comment_views", x => new { x.UserId, x.ViewerUserId });
            });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable(
            name: "comment_views");
    }
}
