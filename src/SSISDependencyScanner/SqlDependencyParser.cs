using Microsoft.SqlServer.TransactSql.ScriptDom;

namespace SSISDependencyScanner;

public static class SqlDependencyParser
{
    public static IReadOnlyList<Dependency> Parse(string sql, string file, string package, string server = "", string database = "")
    {
        var result = new List<Dependency>();
        if (string.IsNullOrWhiteSpace(sql)) return result;

        var parser = new TSql160Parser(initialQuotedIdentifiers: true);
        IList<ParseError> errors;
        using var reader = new StringReader(sql);
        var fragment = parser.Parse(reader, out errors);
        if (errors.Count > 0)
            throw new FormatException(string.Join("; ", errors.Take(5).Select(e => $"Line {e.Line}: {e.Message}")));

        var visitor = new TableVisitor(file, package, server, database);
        fragment.Accept(visitor);
        result.AddRange(visitor.Items);
        return result;
    }

    private sealed class TableVisitor(string file, string package, string server, string defaultDatabase) : TSqlFragmentVisitor
    {
        public List<Dependency> Items { get; } = [];

        public override void ExplicitVisit(NamedTableReference node)
        {
            var identifiers = node.SchemaObject?.Identifiers;
            if (identifiers is { Count: > 0 })
            {
                var parts = identifiers.Select(i => i.Value).ToList();
                var objectName = parts[^1];
                var schema = parts.Count >= 2 ? parts[^2] : "dbo";
                var database = parts.Count >= 3 ? parts[^3] : defaultDatabase;
                var srv = parts.Count >= 4 ? parts[^4] : server;

                Items.Add(new Dependency
                {
                    Server = srv, Database = database, Schema = schema, ObjectName = objectName,
                    Package = package, SourceFile = file, Line = node.StartLine,
                    Operation = "REFERENCE", Confidence = parts.Count >= 3 ? "HIGH" : "MEDIUM",
                    Notes = parts.Count < 3 ? "Database/schema inferred from connection context or defaults." : ""
                });
            }
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(InsertStatement node)
        {
            AddDmlTarget(node.InsertSpecification?.Target, "INSERT");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UpdateStatement node)
        {
            AddDmlTarget(node.UpdateSpecification?.Target, "UPDATE");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(DeleteStatement node)
        {
            AddDmlTarget(node.DeleteSpecification?.Target, "DELETE");
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(MergeStatement node)
        {
            AddDmlTarget(node.MergeSpecification?.Target, "MERGE");
            base.ExplicitVisit(node);
        }

        private void AddDmlTarget(TableReference? target, string operation)
        {
            if (target is NamedTableReference n && n.SchemaObject?.Identifiers is { Count: > 0 } ids)
            {
                var parts = ids.Select(i => i.Value).ToList();
                Items.Add(new Dependency
                {
                    Server = parts.Count >= 4 ? parts[^4] : server,
                    Database = parts.Count >= 3 ? parts[^3] : defaultDatabase,
                    Schema = parts.Count >= 2 ? parts[^2] : "dbo",
                    ObjectName = parts[^1], Package = package, SourceFile = file,
                    Line = n.StartLine, Operation = operation, Confidence = parts.Count >= 3 ? "HIGH" : "MEDIUM"
                });
            }
        }
    }
}
