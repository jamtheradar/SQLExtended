using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Export;
using Xunit;

namespace SQLExtended.Tests.Export;

/// <summary>
/// MSSQLDump v2.0.3's companion files, permissions and DDL triggers (issue #21). The cases are shaped on MSSQLDump's own
/// reference export (tests/ExpectedExport at v2.0.0): a difference from it shows in every matching file of a compare between
/// the two tools, and most of them are differences of a line ending or one batch in the wrong file — which still parses, so
/// only an exact comparison catches it.
/// </summary>
public class MssqlDumpSplitTests
{
    private static string Lf(params string[] lines) => string.Join("\n", lines) + "\n";

    private static Dictionary<string, string> Split(string ddl, string folder = "table", bool ddlTrigger = false, string database = "Fixture")
        => MssqlDumpLayout.Split(ddl, folder, ddlTrigger, database).ToDictionary(f => f.Phase, f => f.Text);

    // ---- Companion files --------------------------------------------------------------------------------------------

    private static readonly string ChildMain = Lf(
        "SET ANSI_NULLS ON",
        "GO",
        "SET QUOTED_IDENTIFIER ON",
        "GO",
        "CREATE TABLE [lab].[Child](",
        "\t[ChildId] [int] IDENTITY(1,1) NOT NULL,",
        "\t[ParentId] [int] NOT NULL,",
        " CONSTRAINT [PK_Child] PRIMARY KEY CLUSTERED ([ChildId] ASC)",
        ") ON [PRIMARY]",
        "GO",
        "ALTER TABLE [lab].[Child] ADD  CONSTRAINT [DF_Child_ParentId]  DEFAULT ((1)) FOR [ParentId]",
        "GO");

    private static readonly string ChildKeys = Lf(
        "ALTER TABLE [lab].[Child]  WITH CHECK ADD  CONSTRAINT [FK_Child_Parent] FOREIGN KEY([ParentId])",
        "REFERENCES [lab].[Parent] ([ParentId])",
        "GO",
        "ALTER TABLE [lab].[Child] CHECK CONSTRAINT [FK_Child_Parent]",
        "GO");

    private static readonly string ChildTriggers = Lf(
        "SET ANSI_NULLS ON",
        "GO",
        "SET QUOTED_IDENTIFIER ON",
        "GO",
        "CREATE TRIGGER [lab].[RejectChild] ON [lab].[Child] AFTER INSERT AS",
        "BEGIN",
        "\tIF EXISTS (SELECT 1 FROM inserted WHERE ParentId = 0) THROW 51020, 'No parent', 1;",
        "END;",
        "GO",
        "ALTER TABLE [lab].[Child] ENABLE TRIGGER [RejectChild]",
        "GO");

    [Fact]
    public void Foreign_keys_and_triggers_go_to_companion_files_and_the_table_keeps_the_rest()
    {
        var files = Split(ChildMain + ChildKeys + ChildTriggers);

        Assert.Equal(new[] { "main", "keys", "triggers" }, files.Keys);
        Assert.Equal(ChildMain, files["main"]);
        Assert.Equal(ChildKeys, files["keys"]);
        Assert.Equal(ChildTriggers, files["triggers"]);
    }

    [Fact]
    public void Extended_properties_permissions_and_role_memberships_have_files_of_their_own()
    {
        string main = Lf("CREATE TABLE [lab].[Note]([Id] [int] NOT NULL) ON [PRIMARY]", "GO");
        string properties = Lf("EXEC sys.sp_addextendedproperty @name=N'MS_Description', @value=N'Notes' , @level0type=N'SCHEMA',@level0name=N'lab', @level1type=N'TABLE',@level1name=N'Note'", "GO");
        string security = Lf("GRANT SELECT ON [lab].[Note] TO [Readers] AS [dbo]", "GO");

        var files = Split(main + properties + security);

        Assert.Equal(main, files["main"]);
        Assert.Equal(properties, files["properties"]);
        Assert.Equal(security, files["security"]);
    }

    [Fact]
    public void A_role_s_memberships_and_permissions_go_to_its_security_file()
    {
        string main = Lf("CREATE ROLE [Readers]", "GO");
        string security = Lf("ALTER ROLE [db_datareader] ADD MEMBER [Readers]", "GO");

        var files = Split(main + security, folder: "role");

        Assert.Equal(main, files["main"]);
        Assert.Equal(security, files["security"]);
    }

    [Fact]
    public void A_module_with_nothing_to_move_is_written_exactly_as_scripted()
    {
        // CRLF inside the definition, LF on the separators: what an SMO script on Windows looks like after Script().
        string ddl = "SET ANSI_NULLS ON\nGO\nSET QUOTED_IDENTIFIER ON\nGO\r\nCREATE PROCEDURE lab.P AS\r\n  SELECT 1\nGO\n";

        var files = Split(ddl, folder: "sp");

        Assert.Single(files);
        Assert.Equal(ddl, files["main"]);
    }

    [Fact]
    public void A_batch_mixing_phases_stays_in_the_object_s_file()
    {
        string ddl = Lf("CREATE TABLE [lab].[T]([Id] [int] NOT NULL)", "GO",
            "GRANT SELECT ON [lab].[T] TO [Readers]", "ALTER TABLE [lab].[T] CHECK CONSTRAINT ALL", "GO");

        var files = Split(ddl);

        Assert.Single(files);
    }

    [Fact]
    public void A_trigger_order_call_goes_with_the_triggers_and_any_other_EXEC_with_the_properties()
    {
        string main = Lf("CREATE TABLE [lab].[T]([Id] [int] NOT NULL)", "GO");
        string triggers = Lf("CREATE TRIGGER [lab].[tr] ON [lab].[T] AFTER INSERT AS SELECT 1", "GO",
            "EXEC sp_settriggerorder @triggername=N'[lab].[tr]', @order=N'First', @stmttype=N'INSERT'", "GO");

        var files = Split(main + triggers);

        Assert.Equal(triggers, files["triggers"]);
        Assert.False(files.ContainsKey("properties"));
    }

    [Fact]
    public void A_DDL_trigger_keeps_every_batch_in_its_own_file()
    {
        string ddl = Lf("CREATE TRIGGER Audit ON DATABASE FOR CREATE_TABLE AS SELECT 1", "GO", "DISABLE TRIGGER Audit ON DATABASE;", "GO",
            "EXEC sys.sp_settriggerorder @triggername=N'Audit', @order=N'Last', @stmttype=N'CREATE_TABLE', @namespace=N'DATABASE';", "GO");

        var files = Split(ddl, folder: "trigger", ddlTrigger: true);

        Assert.Single(files);
        Assert.Equal(ddl, files["main"]);
    }

    [Fact]
    public void Text_the_parser_rejects_is_written_whole_to_the_object_s_file()
    {
        string ddl = Lf("CREATE TABLE [lab].[T]([Id] [int] NOT NULL", "GO", "ALTER TABLE [lab].[T] CHECK CONSTRAINT [FK]", "GO");

        var files = Split(ddl);

        Assert.Single(files);
        Assert.Equal(ddl, files["main"]);
    }

    [Fact]
    public void A_companion_file_is_named_after_the_object_s_file()
    {
        Assert.Equal("dbo.Order.Table.keys.sql", MssqlDumpLayout.CompanionFileName("dbo.Order.Table.sql", "keys"));
        Assert.Equal("dbo.Order.Table~2.triggers.sql", MssqlDumpLayout.CompanionFileName("dbo.Order.Table~2.sql", "triggers"));
    }

    // ---- References to the database itself --------------------------------------------------------------------------

    [Fact]
    public void A_reference_naming_the_source_database_loses_that_part_and_a_string_does_not()
    {
        string ddl = Lf("CREATE VIEW lab.V AS SELECT 'Fixture.lab.T' AS Note, t.Id FROM [fixture].lab.T AS t JOIN Fixture..U AS u ON u.Id = t.Id", "GO");

        var files = Split(ddl, folder: "view");

        Assert.Equal(Lf("CREATE VIEW lab.V AS SELECT 'Fixture.lab.T' AS Note, t.Id FROM lab.T AS t JOIN U AS u ON u.Id = t.Id", "GO"), files["main"]);
    }

    [Fact]
    public void A_reference_to_another_database_is_left_alone()
    {
        string ddl = Lf("CREATE VIEW lab.V AS SELECT Id FROM Archive.lab.T", "GO");

        Assert.Equal(ddl, Split(ddl, folder: "view")["main"]);
    }

    // ---- Graph tables ---------------------------------------------------------------------------------------------

    [Fact]
    public void A_graph_table_s_unique_index_on_its_node_id_is_folded_into_the_CREATE_TABLE()
    {
        string ddl = Lf("CREATE TABLE [lab].[N]([Id] [int] NOT NULL) AS NODE ON [PRIMARY]", "GO",
            "CREATE UNIQUE NONCLUSTERED INDEX [UX_N] ON [lab].[N] ($node_id) WITH (PAD_INDEX = OFF, ONLINE = OFF) ON [PRIMARY]", "GO");

        string main = Split(ddl)["main"];

        Assert.Contains("[Id] [int] NOT NULL, INDEX [UX_N] UNIQUE NONCLUSTERED ($node_id) WITH (PAD_INDEX = OFF) ON [PRIMARY])", main);
        Assert.DoesNotContain("CREATE UNIQUE", main);
    }

    // ---- Permissions ------------------------------------------------------------------------------------------------

    private static readonly HashSet<string> Roles = new(StringComparer.Ordinal) { "Readers", "db_datareader", "public" };

    [Theory]
    [InlineData("GRANT SELECT ON [lab].[T] TO [Readers] AS [dbo]")]
    [InlineData("GRANT SELECT ON [lab].[T] TO [public] AS [dbo]")]
    [InlineData("DENY DELETE ON [lab].[T] TO [Readers] AS [dbo]")]
    [InlineData("CREATE TABLE [lab].[T]([Id] int)")]
    public void A_permission_to_a_role_and_anything_that_is_not_a_permission_are_kept(string sql)
    {
        Assert.Equal(sql, MssqlDumpLayout.ScopePermission(sql, Roles));
    }

    [Fact]
    public void A_permission_to_a_user_is_dropped()
    {
        Assert.Null(MssqlDumpLayout.ScopePermission("GRANT SELECT ON [lab].[T] TO [alice] AS [dbo]", Roles));
    }

    [Fact]
    public void A_grantor_other_than_dbo_becomes_dbo()
    {
        Assert.Equal("GRANT SELECT ON [lab].[T] TO [Readers] AS dbo", MssqlDumpLayout.ScopePermission("GRANT SELECT ON [lab].[T] TO [Readers] AS [owner2]", Roles));
    }

    [Fact]
    public void A_permission_naming_a_role_and_a_user_together_fails_as_it_does_in_MSSQLDump()
    {
        Assert.Throws<InvalidOperationException>(() => MssqlDumpLayout.ScopePermission("GRANT SELECT ON [lab].[T] TO [Readers], [alice]", Roles));
    }

    [Theory]
    [InlineData("lab", "lab")]
    [InlineData("ParcelDdlLast", "ParcelDdlLast")]
    [InlineData("public", "[public]")]
    [InlineData("Order", "[Order]")]
    [InlineData("a b", "[a b]")]
    [InlineData("a]b", "[a]]b]")]
    [InlineData("1st", "[1st]")]
    public void A_name_is_bracketed_only_when_it_has_to_be(string name, string expected)
    {
        Assert.Equal(expected, MssqlDumpLayout.Identifier(name));
    }

    [Fact]
    public void Database_permissions_are_issued_as_dbo_one_batch_each()
    {
        var statements = new[]
        {
            MssqlDumpLayout.DatabasePermission("Grant", "VIEW ANY COLUMN ENCRYPTION KEY DEFINITION", "public"),
            MssqlDumpLayout.DatabasePermission("GrantWithGrant", "CONNECT", "Readers"),
            MssqlDumpLayout.DatabasePermission("Deny", "BACKUP DATABASE", "Readers"),
        };

        Assert.Equal(Lf(
            "GRANT VIEW ANY COLUMN ENCRYPTION KEY DEFINITION TO [public] AS dbo;", "GO",
            "GRANT CONNECT TO Readers WITH GRANT OPTION AS dbo;", "GO",
            "DENY BACKUP DATABASE TO Readers AS dbo;", "GO"), MssqlDumpLayout.DatabasePermissionsScript(statements));
    }

    // ---- DDL triggers -------------------------------------------------------------------------------------------------

    [Fact]
    public void An_enabled_DDL_trigger_is_written_disabled_with_its_firing_order()
    {
        var smo = new[]
        {
            "SET ANSI_NULLS ON",
            "SET QUOTED_IDENTIFIER ON",
            "CREATE TRIGGER ParcelDdlLast ON DATABASE FOR CREATE_TABLE, ALTER_TABLE AS\r\n\tINSERT lab.DdlOrderLog (StepName) VALUES ('last');",
            "ENABLE TRIGGER [ParcelDdlLast] ON DATABASE",
        };

        var batches = MssqlDumpLayout.DdlTriggerBatches(smo, "ParcelDdlLast", enabled: true, new[] { ("ALTER_TABLE", "Last"), ("CREATE_TABLE", "Last") });

        Assert.Equal(
            "SET ANSI_NULLS ON\nGO\nSET QUOTED_IDENTIFIER ON\nGO\n" +
            "CREATE TRIGGER ParcelDdlLast ON DATABASE FOR CREATE_TABLE, ALTER_TABLE AS\r\n\tINSERT lab.DdlOrderLog (StepName) VALUES ('last');\nGO\n" +
            "DISABLE TRIGGER ParcelDdlLast ON DATABASE;\nGO\n" +
            "EXEC sys.sp_settriggerorder @triggername=N'ParcelDdlLast', @order=N'Last', @stmttype=N'ALTER_TABLE', @namespace=N'DATABASE';\nGO\n" +
            "EXEC sys.sp_settriggerorder @triggername=N'ParcelDdlLast', @order=N'Last', @stmttype=N'CREATE_TABLE', @namespace=N'DATABASE';\nGO\n",
            MssqlDumpLayout.Script(batches));
    }

    [Fact]
    public void A_disabled_DDL_trigger_keeps_SMO_s_own_DISABLE_and_gets_nothing_more()
    {
        var smo = new[] { "CREATE TRIGGER Off ON DATABASE FOR CREATE_TABLE AS SELECT 1", "DISABLE TRIGGER [Off] ON DATABASE" };

        Assert.Equal(smo, MssqlDumpLayout.DdlTriggerBatches(smo, "Off", enabled: false, null));
    }

    [Fact]
    public void A_trigger_name_with_a_quote_is_escaped_in_its_order_call()
    {
        var batches = MssqlDumpLayout.DdlTriggerBatches(new[] { "CREATE TRIGGER [O'Brien] ON DATABASE FOR CREATE_TABLE AS SELECT 1" }, "O'Brien", false, new[] { ("CREATE_TABLE", "First") });

        Assert.Contains("@triggername=N'[O''Brien]'", batches.Last());
    }
}
