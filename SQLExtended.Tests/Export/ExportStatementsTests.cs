using System.IO;
using System.Linq;
using Microsoft.SqlServer.TransactSql.ScriptDom;
using SQLExtended.Export;
using Xunit;

namespace SQLExtended.Tests.Export;

/// <summary>
/// What the SQLExtended layout writes beyond SMO's scripts (issue #21): CREATE OR ALTER, permissions and role memberships.
/// Every statement is parsed back, because a script that doesn't parse is the one thing a reader of the export would trip on.
/// </summary>
public class ExportStatementsTests
{
    private static void AssertParses(string sql)
    {
        new TSql170Parser(initialQuotedIdentifiers: true).Parse(new StringReader(sql), out var errors);
        Assert.True(errors.Count == 0, errors.Count == 0 ? "" : $"{errors[0].Message} in: {sql}");
    }

    [Theory]
    [InlineData("CREATE PROCEDURE dbo.usp_A AS SELECT 1", "CREATE OR ALTER PROCEDURE dbo.usp_A AS SELECT 1")]
    [InlineData("CREATE PROC dbo.usp_A AS SELECT 1", "CREATE OR ALTER PROC dbo.usp_A AS SELECT 1")]
    [InlineData("create view dbo.V as select 1 as a", "create OR ALTER view dbo.V as select 1 as a")]
    [InlineData("CREATE FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1 END", "CREATE OR ALTER FUNCTION dbo.F() RETURNS int AS BEGIN RETURN 1 END")]
    [InlineData("CREATE TRIGGER dbo.T ON dbo.X AFTER INSERT AS SELECT 1", "CREATE OR ALTER TRIGGER dbo.T ON dbo.X AFTER INSERT AS SELECT 1")]
    [InlineData("CREATE TRIGGER DdlLog ON DATABASE FOR CREATE_TABLE AS SELECT 1", "CREATE OR ALTER TRIGGER DdlLog ON DATABASE FOR CREATE_TABLE AS SELECT 1")]
    public void A_module_becomes_CREATE_OR_ALTER(string statement, string expected)
    {
        string result = ExportStatements.ToCreateOrAlter(statement);

        Assert.Equal(expected, result);
        AssertParses(result);
    }

    [Fact]
    public void A_comment_before_the_CREATE_is_kept_and_skipped()
    {
        // A module's text is stored as its author wrote it, header comment and all.
        const string statement = "-- Returns the open orders\r\n/* v2 */\r\n\r\nCREATE PROCEDURE dbo.usp_Open AS SELECT 1";

        string result = ExportStatements.ToCreateOrAlter(statement);

        Assert.Equal("-- Returns the open orders\r\n/* v2 */\r\n\r\nCREATE OR ALTER PROCEDURE dbo.usp_Open AS SELECT 1", result);
    }

    [Theory]
    [InlineData("CREATE OR ALTER PROCEDURE dbo.usp_A AS SELECT 1")]
    [InlineData("CREATE TABLE dbo.T (Id int NOT NULL)")]
    [InlineData("CREATE NONCLUSTERED INDEX IX_T ON dbo.T (Id)")]
    [InlineData("CREATE TYPE dbo.Phone FROM varchar(20) NULL")]
    [InlineData("CREATE SCHEMA Sales AUTHORIZATION dbo")]
    [InlineData("CREATE USER Ann FOR LOGIN Ann")]
    [InlineData("ALTER TABLE dbo.T ENABLE TRIGGER T1")]
    [InlineData("SET ANSI_NULLS ON")]
    [InlineData("-- CREATE PROCEDURE in a comment\r\nSELECT 1")]
    [InlineData("")]
    [InlineData(null)]
    public void Anything_else_is_left_alone(string statement)
    {
        Assert.Equal(statement, ExportStatements.ToCreateOrAlter(statement));
    }

    [Theory]
    [InlineData(1, "G", "SELECT", "dbo", "Orders", null, null, "Reader", "GRANT SELECT ON [dbo].[Orders] TO [Reader];")]
    [InlineData(1, "W", "UPDATE", "dbo", "Orders", "Status", null, "Clerk", "GRANT UPDATE ON [dbo].[Orders] ([Status]) TO [Clerk] WITH GRANT OPTION;")]
    [InlineData(1, "D", "DELETE", "dbo", "Orders", null, null, "Clerk", "DENY DELETE ON [dbo].[Orders] TO [Clerk];")]
    [InlineData(0, "G", "CREATE TABLE", null, null, null, null, "Dev", "GRANT CREATE TABLE TO [Dev];")]
    [InlineData(3, "G", "SELECT", null, "Sales", null, null, "Reader", "GRANT SELECT ON SCHEMA::[Sales] TO [Reader];")]
    [InlineData(4, "G", "IMPERSONATE", null, "Svc", null, "USER", "Ann", "GRANT IMPERSONATE ON USER::[Svc] TO [Ann];")]
    [InlineData(4, "G", "ALTER", null, "Readers", null, "ROLE", "Ann", "GRANT ALTER ON ROLE::[Readers] TO [Ann];")]
    [InlineData(5, "G", "REFERENCES", null, "Clr", null, null, "Dev", "GRANT REFERENCES ON ASSEMBLY::[Clr] TO [Dev];")]
    [InlineData(6, "G", "EXECUTE", "dbo", "OrderLines", null, null, "App", "GRANT EXECUTE ON TYPE::[dbo].[OrderLines] TO [App];")]
    [InlineData(1, "G", "SELECT", "dbo", "Odd]Name", null, null, "Odd]User", "GRANT SELECT ON [dbo].[Odd]]Name] TO [Odd]]User];")]
    public void Each_kind_of_permission_is_written_as_SQL_Server_takes_it(
        int cls, string state, string permission, string schema, string name, string column, string kind, string grantee, string expected)
    {
        var row = new PermissionRow { Class = cls, State = state, Permission = permission, Schema = schema, Name = name, Column = column, PrincipalKind = kind, Grantee = grantee };

        string statement = ExportStatements.Statement(row);

        Assert.Equal(expected, statement);
        AssertParses(statement);
    }

    [Fact]
    public void A_permission_class_this_export_does_not_write_is_left_out()
    {
        // 10 is an XML schema collection, 24 a symmetric key: nothing in the export holds them.
        Assert.Null(ExportStatements.Statement(new PermissionRow { Class = 24, State = "G", Permission = "CONTROL", Name = "K", Grantee = "Ann" }));
        Assert.Null(ExportStatements.KeyFor(new PermissionRow { Class = 10, Name = "X", Grantee = "Ann" }));
    }

    [Fact]
    public void A_database_wide_permission_goes_in_the_grantees_file_and_one_on_a_principal_in_that_principals()
    {
        Assert.Equal(ExportStatements.PrincipalKey("Dev"), ExportStatements.KeyFor(new PermissionRow { Class = 0, Grantee = "Dev" }));
        Assert.Equal(ExportStatements.PrincipalKey("Svc"), ExportStatements.KeyFor(new PermissionRow { Class = 4, Name = "Svc", Grantee = "Ann" }));
        Assert.Equal(ExportStatements.ObjectKey("dbo", "Orders"), ExportStatements.KeyFor(new PermissionRow { Class = 1, Schema = "dbo", Name = "Orders", Grantee = "Ann" }));
    }

    [Fact]
    public void A_files_statements_come_out_in_the_same_order_whatever_order_the_server_returns_them_in()
    {
        // The server's row order is not guaranteed; a reordering on its own would show as a changed file.
        PermissionRow Row(string permission, string grantee, string column = null) =>
            new() { Class = 1, State = "G", Permission = permission, Schema = "dbo", Name = "Orders", Column = column, Grantee = grantee };
        var rows = new[] { Row("UPDATE", "Clerk"), Row("SELECT", "Reader"), Row("SELECT", "Clerk"), Row("SELECT", "Clerk", "Status") };

        string Script(System.Collections.Generic.IEnumerable<PermissionRow> order)
        {
            var index = new SecurityIndex();
            foreach (var row in order) index.AddPermission(row);
            return index.ScriptFor(ExportStatements.ObjectKey("dbo", "Orders"));
        }

        string forwards = Script(rows);
        Assert.Equal(forwards, Script(rows.Reverse()));
        Assert.Equal(
            "GRANT SELECT ON [dbo].[Orders] TO [Clerk];\r\n"
            + "GRANT SELECT ON [dbo].[Orders] TO [Reader];\r\n"
            + "GRANT UPDATE ON [dbo].[Orders] TO [Clerk];\r\n"
            + "GRANT SELECT ON [dbo].[Orders] ([Status]) TO [Clerk];\r\n"
            + "GO\r\n\r\n",
            forwards);
    }

    [Fact]
    public void A_principals_file_gets_its_memberships_then_its_permissions()
    {
        var index = new SecurityIndex();
        index.AddMembership("Writers", "Ann");
        index.AddMembership("Readers", "Ann");
        index.AddMembership("Readers", "Bob");
        index.AddPermission(new PermissionRow { Class = 0, State = "G", Permission = "SHOWPLAN", Grantee = "Ann" });

        string script = index.ScriptFor(ExportStatements.PrincipalKey("Ann"));

        Assert.Equal(
            "ALTER ROLE [Readers] ADD MEMBER [Ann];\r\nALTER ROLE [Writers] ADD MEMBER [Ann];\r\nGO\r\n\r\n"
            + "GRANT SHOWPLAN TO [Ann];\r\nGO\r\n\r\n",
            script);
        AssertParses(script.Replace("GO\r\n", ""));
    }

    [Fact]
    public void Each_option_turns_off_only_its_own_statements()
    {
        var index = new SecurityIndex { IncludePermissions = false };
        index.AddMembership("Readers", "Ann");
        index.AddPermission(new PermissionRow { Class = 0, State = "G", Permission = "SHOWPLAN", Grantee = "Ann" });

        Assert.Equal("ALTER ROLE [Readers] ADD MEMBER [Ann];\r\nGO\r\n\r\n", index.ScriptFor(ExportStatements.PrincipalKey("Ann")));

        index.IncludePermissions = true;
        index.IncludeMemberships = false;
        Assert.Equal("GRANT SHOWPLAN TO [Ann];\r\nGO\r\n\r\n", index.ScriptFor(ExportStatements.PrincipalKey("Ann")));
    }

    [Fact]
    public void An_object_with_no_permissions_gets_nothing_appended()
    {
        var index = new SecurityIndex();
        index.AddPermission(new PermissionRow { Class = 1, State = "G", Permission = "SELECT", Schema = "dbo", Name = "Orders", Grantee = "Ann" });

        Assert.Equal("", index.ScriptFor(ExportStatements.ObjectKey("dbo", "Customers")));
        Assert.Equal("", index.ScriptFor(null));
    }

    [Fact]
    public void The_MSSQLDump_layout_gets_none_of_it_and_the_default_gets_all_of_it()
    {
        var none = SchemaExportOptions.None;
        var all = SchemaExportOptions.Default;

        Assert.False(none.Permissions || none.CreateOrAlter || none.UsersRolesAssemblies);
        Assert.True(all.Permissions && all.CreateOrAlter && all.UsersRolesAssemblies);
    }
}
