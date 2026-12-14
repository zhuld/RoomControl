using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using RoomControl.Api.Data;

namespace RoomControl.Api.Data.Migrations;

[DbContext(typeof(ControlDbContext))]
[Migration("20261214120000_AddAnalogSerialJoinValues")]
public sealed class AddAnalogSerialJoinValues : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<ushort>(
            name: "AnalogValue",
            table: "JoinSnapshots",
            type: "INTEGER",
            nullable: true);

        migrationBuilder.AddColumn<string>(
            name: "SerialValue",
            table: "JoinSnapshots",
            type: "TEXT",
            nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn(name: "AnalogValue", table: "JoinSnapshots");
        migrationBuilder.DropColumn(name: "SerialValue", table: "JoinSnapshots");
    }
}
