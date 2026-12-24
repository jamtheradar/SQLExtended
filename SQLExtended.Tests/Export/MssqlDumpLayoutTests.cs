using System;
using System.Collections.Generic;
using System.Linq;
using SQLExtended.Export;
using Xunit;

namespace SQLExtended.Tests.Export;

/// <summary>
/// The MSSQLDump layout (issue #21). Each case pins a rule copied from MSSQLDump's Export-MssqlDump.ps1: a difference
/// from it would show in every matching file of a compare between the two tools' exports.
/// </summary>
public class MssqlDumpLayoutTests
{
    private static HashSet<string> NewUsedSet() => new(StringComparer.OrdinalIgnoreCase);

    [Theory]
    [InlineData("Tables", "table")]
    [InlineData("Views", "view")]
    [InlineData("Stored Procedures", "sp")]
    [InlineData("Functions", "udf")]
    [InlineData(@"Types\User-defined Data Types", "type")]
    [InlineData("Sequences", "seq")]
    [InlineData("Synonyms", "synonym")]
    [InlineData(@"Security\Schemas", "schema")]
    [InlineData("Database Triggers", "trigger")]
    [InlineData(@"Security\Roles", "role")]
    public void Each_type_goes_in_the_folder_MSSQLDump_uses(string sqlExtendedFolder, string expected)
    {
        Assert.Equal(expected, MssqlDumpLayout.FolderFor(sqlExtendedFolder));
    }

    [Theory]
    [InlineData("Assemblies")]
    [InlineData(@"Security\Users")]
    public void A_type_MSSQLDump_does_not_export_has_no_folder(string sqlExtendedFolder)
    {
        Assert.Null(MssqlDumpLayout.FolderFor(sqlExtendedFolder));
    }

    [Fact]
    public void Every_SQLExtended_type_folder_MSSQLDump_exports_has_a_folder_the_cleanup_recognises()
    {
        foreach (string folder in ExportFileNaming.TypeFolders)
        {
            string mssqlDump = MssqlDumpLayout.FolderFor(folder);
            if (mssqlDump != null) Assert.True(ExportFileNaming.IsTypeFolder(mssqlDump, ExportLayout.MssqlDump), folder);
        }
    }

    [Fact]
    public void Each_layout_cleans_only_its_own_folders()
    {
        Assert.False(ExportFileNaming.IsTypeFolder("sp", ExportLayout.SQLExtended));
        Assert.False(ExportFileNaming.IsTypeFolder("Stored Procedures", ExportLayout.MssqlDump));
        Assert.False(ExportFileNaming.IsTypeFolder("sp"));
    }

    [Fact]
    public void A_file_is_named_schema_name_and_SMO_type()
    {
        Assert.Equal("dbo.GetOrders.StoredProcedure.sql", MssqlDumpLayout.FileName(NewUsedSet(), "dbo", "GetOrders", "StoredProcedure"));
        Assert.Equal("Sales.Schema.sql", MssqlDumpLayout.FileName(NewUsedSet(), null, "Sales", "Schema"));
    }

    [Fact]
    public void Characters_Windows_refuses_become_underscores_and_nothing_is_trimmed()
    {
        Assert.Equal("dbo.A_B_C.Table.sql", MssqlDumpLayout.FileName(NewUsedSet(), "dbo", "A/B:C", "Table"));
        Assert.Equal("dbo.Foo. .Table.sql", MssqlDumpLayout.FileName(NewUsedSet(), "dbo", "Foo. ", "Table"));
    }

    [Fact]
    public void Names_that_differ_only_in_case_get_a_numbered_stem()
    {
        var used = NewUsedSet();
        Assert.Equal("dbo.foo.Table.sql", MssqlDumpLayout.FileName(used, "dbo", "foo", "Table"));
        Assert.Equal("dbo.Foo.Table~2.sql", MssqlDumpLayout.FileName(used, "dbo", "Foo", "Table"));
    }

    [Fact]
    public void Both_type_groups_share_the_type_folder_without_colliding()
    {
        var used = NewUsedSet();
        Assert.Equal("dbo.Phone.UserDefinedTableType.sql", MssqlDumpLayout.FileName(used, "dbo", "Phone", "UserDefinedTableType"));
        Assert.Equal("dbo.Phone.UserDefinedDataType.sql", MssqlDumpLayout.FileName(used, "dbo", "Phone", "UserDefinedDataType"));
    }

    [Fact]
    public void Names_sort_ordinally_upper_case_first()
    {
        // v2.0.3 sorts with StringComparer.Ordinal; before, it was the current culture (lower case first).
        var names = new List<(string, string)> { ("dbo", "foo"), ("dbo", "Foo"), ("audit", "x"), ("Audit", "x") };
        names.Sort((a, b) => MssqlDumpLayout.CompareNames(a.Item1, a.Item2, b.Item1, b.Item2));
        Assert.Equal(new[] { ("Audit", "x"), ("audit", "x"), ("dbo", "Foo"), ("dbo", "foo") }, names);
    }

    [Fact]
    public void Batches_are_trimmed_at_the_end_and_each_followed_by_GO_with_no_blank_line_all_in_LF()
    {
        string script = MssqlDumpLayout.Script(new[] { "SET ANSI_NULLS ON  \r\n", "   ", "  CREATE TABLE [dbo].[T]([Id] int)\n" });
        Assert.Equal("SET ANSI_NULLS ON\nGO\n  CREATE TABLE [dbo].[T]([Id] int)\nGO\n", script);
    }

    [Fact]
    public void A_batch_that_already_ends_in_GO_gets_no_second_one()
    {
        Assert.Equal("SELECT 1\r\ngo\n", MssqlDumpLayout.Script(new[] { "SELECT 1\r\ngo" }));
    }

    [Fact]
    public void Line_endings_inside_a_definition_are_kept()
    {
        Assert.Equal("CREATE VIEW v AS\r\nSELECT 1\nGO\n", MssqlDumpLayout.Script(new[] { "CREATE VIEW v AS\r\nSELECT 1" }));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE GetOrders AS SELECT 1", "CREATE PROCEDURE Sales.GetOrders AS SELECT 1")]
    [InlineData("CREATE PROCEDURE [GetOrders] AS SELECT 1", "CREATE PROCEDURE Sales.[GetOrders] AS SELECT 1")]
    [InlineData("CREATE OR ALTER VIEW v AS SELECT 1 AS a", "CREATE OR ALTER VIEW Sales.v AS SELECT 1 AS a")]
    [InlineData("CREATE FUNCTION f() RETURNS int AS BEGIN RETURN 1 END", "CREATE FUNCTION Sales.f() RETURNS int AS BEGIN RETURN 1 END")]
    [InlineData("CREATE TRIGGER trg ON [Sales].[T] AFTER INSERT AS SELECT 1", "CREATE TRIGGER Sales.trg ON [Sales].[T] AFTER INSERT AS SELECT 1")]
    public void An_unqualified_module_name_gets_the_object_schema(string sql, string expected)
    {
        Assert.Equal(expected, MssqlDumpLayout.QualifyModuleNames(sql, "Sales"));
    }

    [Theory]
    [InlineData("CREATE PROCEDURE [dbo].[GetOrders] AS SELECT 1")]                       // already qualified
    [InlineData("ALTER PROCEDURE GetOrders AS SELECT 1")]                                 // ALTER is left alone
    [InlineData("CREATE TRIGGER ddl ON DATABASE FOR CREATE_TABLE AS SELECT 1")]           // a DDL trigger has no schema
    [InlineData("CREATE PROCEDURE GetOrders AS SELECT FROM")]                             // the parser rejects it
    public void Anything_else_is_left_as_it_is(string sql)
    {
        Assert.Equal(sql, MssqlDumpLayout.QualifyModuleNames(sql, "dbo"));
    }

    [Fact]
    public void Every_module_in_a_multi_batch_file_is_qualified_and_brackets_in_the_schema_are_escaped()
    {
        string sql = "CREATE TABLE [x]([Id] int)\r\nGO\r\nCREATE TRIGGER t1 ON [x] AFTER INSERT AS SELECT 1\r\nGO\r\nCREATE TRIGGER t2 ON [x] AFTER DELETE AS SELECT 2\r\nGO\r\n";
        string result = MssqlDumpLayout.QualifyModuleNames(sql, "a]b");
        Assert.Contains("CREATE TRIGGER [a]]b].t1", result);
        Assert.Contains("CREATE TRIGGER [a]]b].t2", result);
        Assert.Contains("CREATE TABLE [x]", result);
    }
}
