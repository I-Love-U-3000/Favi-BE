using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Favi_BE.Migrations
{
    /// <inheritdoc />
    public partial class AddTasteProfile : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "taste_profiles",
                columns: table => new
                {
                    profile_id = table.Column<Guid>(type: "uuid", nullable: false),
                    version = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_taste_profiles", x => x.profile_id);
                    table.CheckConstraint("CK_taste_profiles_version", "\"version\" >= 1");
                    table.ForeignKey(
                        name: "FK_taste_profiles_Profiles_profile_id",
                        column: x => x.profile_id,
                        principalTable: "Profiles",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "taste_clusters",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    centroid = table.Column<float[]>(type: "real[]", nullable: false),
                    weight = table.Column<double>(type: "double precision", nullable: false),
                    locked = table.Column<bool>(type: "boolean", nullable: false),
                    label = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    source = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    updated_at = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    profile_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_taste_clusters", x => x.id);
                    table.CheckConstraint("CK_taste_clusters_centroid", "array_ndims(centroid) = 1 AND cardinality(centroid) = 512");
                    table.CheckConstraint("CK_taste_clusters_source", "source IN ('onboarding', 'like', 'image', 'keyword')");
                    table.CheckConstraint("CK_taste_clusters_weight", "weight >= 0 AND weight <= 1");
                    table.ForeignKey(
                        name: "FK_taste_clusters_taste_profiles_profile_id",
                        column: x => x.profile_id,
                        principalTable: "taste_profiles",
                        principalColumn: "profile_id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_taste_clusters_profile_id",
                table: "taste_clusters",
                column: "profile_id");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "taste_clusters");

            migrationBuilder.DropTable(
                name: "taste_profiles");
        }
    }
}
