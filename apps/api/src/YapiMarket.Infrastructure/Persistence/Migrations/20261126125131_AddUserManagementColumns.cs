using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace YapiMarket.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddUserManagementColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "MustChangePassword",
                table: "Users",
                type: "bit",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "AdminVersion",
                table: "Users",
                type: "int",
                nullable: false,
                defaultValue: 0);

            // Add nullable, backfill from the user stamp (a null stamp becomes empty), then make NOT NULL: works on empty and populated tables.
            migrationBuilder.AddColumn<string>(
                name: "UserSecurityStamp",
                table: "AuthSessions",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.Sql("UPDATE s SET s.UserSecurityStamp = ISNULL(u.SecurityStamp, N'') FROM dbo.AuthSessions s JOIN dbo.Users u ON u.Id = s.UserId");

            migrationBuilder.AlterColumn<string>(
                name: "UserSecurityStamp",
                table: "AuthSessions",
                type: "nvarchar(max)",
                nullable: false,
                oldClrType: typeof(string),
                oldType: "nvarchar(max)",
                oldNullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MustChangePassword",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "AdminVersion",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "UserSecurityStamp",
                table: "AuthSessions");
        }
    }
}
