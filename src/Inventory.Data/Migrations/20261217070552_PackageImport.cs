using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Inventory.Data.Migrations
{
    /// <inheritdoc />
    public partial class PackageImport : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Folder",
                table: "Packages",
                type: "TEXT",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReplacedDefinition",
                table: "Packages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReplacedUtc",
                table: "Packages",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "RequireApproved",
                table: "Deployments",
                type: "INTEGER",
                nullable: false,
                // Bestehende Deployments wissen nicht, ob ihr Starter freigeben durfte: vorsichtshalber nur mit Freigabe fortsetzen.
                defaultValue: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Folder",
                table: "Packages");

            migrationBuilder.DropColumn(
                name: "ReplacedDefinition",
                table: "Packages");

            migrationBuilder.DropColumn(
                name: "ReplacedUtc",
                table: "Packages");

            migrationBuilder.DropColumn(
                name: "RequireApproved",
                table: "Deployments");
        }
    }
}
