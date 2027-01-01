using System.Globalization;
using System.Text;
using System.Text.Json;

namespace App;

/// <summary>An ordered row of column/value pairs (values: null, bool, long, double, string).</summary>
public class Row : IEnumerable<KeyValuePair<string, object>>
{
    private readonly List<KeyValuePair<string, object>> _fields = new();

    public Row() { }
    public Row(IEnumerable<KeyValuePair<string, object>> fields) => _fields.AddRange(fields);

    public object Get(string col)
    {
        foreach (var kv in _fields) if (kv.Key == col) return kv.Value;
        return null;
    }

    public void Set(string col, object value)
    {
        for (int i = 0; i < _fields.Count; i++)
        {
            if (_fields[i].Key == col)
            {
                _fields[i] = new KeyValuePair<string, object>(col, value);
                return;
            }
        }
        _fields.Add(new KeyValuePair<string, object>(col, value));
    }

    public void Update(IEnumerable<KeyValuePair<string, object>> patch)
    {
        foreach (var kv in patch) Set(kv.Key, kv.Value);
    }

    public IEnumerator<KeyValuePair<string, object>> GetEnumerator() => _fields.GetEnumerator();
    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => _fields.GetEnumerator();
}

public record Condition(string Column, string Op, object Value);

public static class SqlValues
{
    public static object Parse(string raw)
    {
        string v = raw.Trim();
        if (v.Equals("null", StringComparison.OrdinalIgnoreCase)) return null;
        if (v.Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        if (v.Equals("false", StringComparison.OrdinalIgnoreCase)) return false;
        if (v.Length >= 2 && ((v[0] == '\'' && v[^1] == '\'') || (v[0] == '"' && v[^1] == '"')))
            return v[1..^1];
        if (v.Contains('.'))
        {
            if (double.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out double d)) return d;
        }
        else if (long.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)) return n;
        return v;
    }

    public static bool IsNumber(object v) => v is long or int or double or float or bool;

    private static double AsDouble(object v) => v is bool b ? (b ? 1.0 : 0.0) : Convert.ToDouble(v, CultureInfo.InvariantCulture);

    public static bool Equal(object a, object b)
    {
        if (a == null || b == null) return a == null && b == null;
        if (IsNumber(a) && IsNumber(b)) return AsDouble(a) == AsDouble(b);
        return a.Equals(b);
    }

    public static int Compare(object a, object b)
    {
        if (IsNumber(a) && IsNumber(b)) return AsDouble(a).CompareTo(AsDouble(b));
        if (a is string sa && b is string sb) return string.CompareOrdinal(sa, sb);
        throw new InvalidOperationException($"Cannot compare {a} and {b}");
    }

    public static bool Match(Row row, List<Condition> conds)
    {
        if (conds == null || conds.Count == 0) return true;
        foreach (var c in conds)
        {
            object rv = row.Get(c.Column);
            switch (c.Op)
            {
                case "=": if (!Equal(rv, c.Value)) return false; break;
                case "!=": if (Equal(rv, c.Value)) return false; break;
                case ">": if (rv == null || Compare(rv, c.Value) <= 0) return false; break;
                case "<": if (rv == null || Compare(rv, c.Value) >= 0) return false; break;
                case ">=": if (rv == null || Compare(rv, c.Value) < 0) return false; break;
                case "<=": if (rv == null || Compare(rv, c.Value) > 0) return false; break;
            }
        }
        return true;
    }

    public static List<Condition> AsConds(object where) => where is string w ? ParseWhere(w) : (List<Condition>)where;

    public static List<Condition> ParseWhere(string expr)
    {
        if (string.IsNullOrWhiteSpace(expr)) return null;
        string normalized = expr.Replace(" and ", " AND ", StringComparison.OrdinalIgnoreCase);
        var conds = new List<Condition>();
        foreach (string part in normalized.Split(" AND ", StringSplitOptions.None))
        {
            string p = part.Trim();
            foreach (string op in new[] { "!=", ">=", "<=", "=", ">", "<" })
            {
                int idx = p.IndexOf(op, StringComparison.Ordinal);
                if (idx >= 0)
                {
                    conds.Add(new Condition(p[..idx].Trim(), op, Parse(p[(idx + op.Length)..])));
                    break;
                }
            }
        }
        return conds;
    }

    /// <summary>Canonical key for hash-based indexes (matching Python's int/float/str key equality).</summary>
    public static string KeyOf(object v)
    {
        if (v == null) return "\0null";
        if (v is bool b) return "\0num:" + (b ? "1" : "0");
        if (IsNumber(v))
        {
            double d = AsDouble(v);
            return "\0num:" + d.ToString("R", CultureInfo.InvariantCulture);
        }
        return "\0str:" + v;
    }

    /// <summary>Python-style repr for values, rows and result lists.</summary>
    public static string PyRepr(object obj)
    {
        if (obj == null) return "None";
        if (obj is bool b) return b ? "True" : "False";
        if (obj is double d)
        {
            string s = d.ToString("R", CultureInfo.InvariantCulture);
            if (!s.Contains('.') && !s.Contains('E') && !s.Contains('e')) s += ".0";
            return s;
        }
        if (obj is long or int) return Convert.ToString(obj, CultureInfo.InvariantCulture);
        if (obj is string s2)
        {
            char quote = s2.Contains('\'') && !s2.Contains('"') ? '"' : '\'';
            var sb = new StringBuilder().Append(quote);
            foreach (char ch in s2)
            {
                if (ch == '\\' || ch == quote) sb.Append('\\');
                if (ch == '\n') sb.Append("n");
                else if (ch == '\r') sb.Append("r");
                else if (ch == '\t') sb.Append("t");
                else sb.Append(ch);
            }
            return sb.Append(quote).ToString();
        }
        if (obj is Row row)
            return "{" + string.Join(", ", row.Select(kv => PyRepr(kv.Key) + ": " + PyRepr(kv.Value))) + "}";
        if (obj is System.Collections.IEnumerable seq)
        {
            var items = new List<string>();
            foreach (var item in seq) items.Add(PyRepr(item));
            return "[" + string.Join(", ", items) + "]";
        }
        return obj.ToString();
    }
}

public class Table
{
    public string Name;
    public List<string> Columns;
    public string PrimaryKey;
    public List<Row> Rows = new();
    public Dictionary<string, Dictionary<string, List<int>>> Indexes = new();

    public Table(string name, IEnumerable<string> columns, string primaryKey = null)
    {
        Name = name;
        Columns = columns.ToList();
        PrimaryKey = primaryKey;
    }

    public Dictionary<string, List<int>> CreateIndex(string col)
    {
        var idx = new Dictionary<string, List<int>>();
        for (int i = 0; i < Rows.Count; i++)
        {
            string key = SqlValues.KeyOf(Rows[i].Get(col));
            if (!idx.TryGetValue(key, out var list)) idx[key] = list = new List<int>();
            list.Add(i);
        }
        Indexes[col] = idx;
        return idx;
    }

    public int Insert(Row row)
    {
        var rec = new Row(Columns.Select(c => new KeyValuePair<string, object>(c, row.Get(c))));
        if (PrimaryKey != null)
        {
            foreach (var r in Rows)
                if (SqlValues.Equal(r.Get(PrimaryKey), rec.Get(PrimaryKey)))
                    throw new ArgumentException($"duplicate primary key {PrimaryKey}={SqlValues.PyRepr(rec.Get(PrimaryKey))}");
        }
        int i = Rows.Count;
        Rows.Add(rec);
        foreach (var (col, idx) in Indexes)
        {
            string key = SqlValues.KeyOf(rec.Get(col));
            if (!idx.TryGetValue(key, out var list)) idx[key] = list = new List<int>();
            list.Add(i);
        }
        return i;
    }

    public List<Row> Select(object where = null, List<string> columns = null, string orderBy = null, int? limit = null)
    {
        var cols = columns != null && columns.Count > 0 ? columns : Columns;
        var conds = SqlValues.AsConds(where);
        List<Row> candidates = null;
        if (conds != null && conds.Count == 1 && conds[0].Op == "=" && Indexes.TryGetValue(conds[0].Column, out var idx))
        {
            string key = SqlValues.KeyOf(conds[0].Value);
            candidates = idx.TryGetValue(key, out var positions)
                ? positions.Select(i => Rows[i]).ToList()
                : new List<Row>();
        }
        candidates ??= new List<Row>(Rows);

        var output = new List<Row>();
        foreach (var r in candidates)
            if (SqlValues.Match(r, conds))
                output.Add(new Row(cols.Select(c => new KeyValuePair<string, object>(c, r.Get(c)))));

        ApplyOrderAndLimit(output, orderBy, limit);
        return output;
    }

    public static void ApplyOrderAndLimit(List<Row> rows, string orderBy, int? limit)
    {
        if (!string.IsNullOrEmpty(orderBy))
        {
            bool desc = orderBy.StartsWith('-');
            string key = orderBy.TrimStart('-');
            var indexed = rows.Select((r, i) => (r, i)).ToList();
            indexed.Sort((x, y) =>
            {
                object a = x.r.Get(key), b = y.r.Get(key);
                int cmp;
                if (a == null && b == null) cmp = 0;
                else if (a == null) cmp = 1;   // Python sort key: (isNone, value)
                else if (b == null) cmp = -1;
                else cmp = SqlValues.Compare(a, b);
                if (desc) cmp = -cmp;
                return cmp != 0 ? cmp : x.i.CompareTo(y.i);
            });
            rows.Clear();
            rows.AddRange(indexed.Select(t => t.r));
        }
        if (limit.HasValue && rows.Count > limit.Value)
            rows.RemoveRange(limit.Value, rows.Count - limit.Value);
    }

    public int Update(object where, Dictionary<string, object> patch)
    {
        var conds = SqlValues.AsConds(where);
        int n = 0;
        foreach (var r in Rows)
        {
            if (SqlValues.Match(r, conds))
            {
                foreach (var (k, v) in patch)
                    if (Columns.Contains(k)) r.Set(k, v);
                n++;
            }
        }
        foreach (var col in Indexes.Keys.ToList()) CreateIndex(col);
        return n;
    }

    public int Delete(object where)
    {
        var conds = SqlValues.AsConds(where);
        int before = Rows.Count;
        Rows = Rows.Where(r => !SqlValues.Match(r, conds)).ToList();
        foreach (var col in Indexes.Keys.ToList()) CreateIndex(col);
        return before - Rows.Count;
    }
}

public class Database
{
    public Dictionary<string, Table> Tables = new();
    public string Path;

    public Database(string path = null)
    {
        Path = path;
        if (path != null && File.Exists(path)) Load(path);
    }

    public Table CreateTable(string name, IEnumerable<string> columns, string primaryKey = null)
    {
        var t = new Table(name, columns, primaryKey);
        Tables[name] = t;
        return t;
    }

    private static int FindKeyword(string text, string keyword)
    {
        int pos = text.IndexOf(keyword, StringComparison.OrdinalIgnoreCase);
        return pos;
    }

    private static (string where, string orderBy, int? limit) ParseClauses(string tail)
    {
        string where = null, orderBy = null;
        int? limit = null;
        string low = tail.ToLowerInvariant();

        int wpos = low.IndexOf("where ", StringComparison.Ordinal);
        if (wpos >= 0)
        {
            int start = wpos + 6, end = tail.Length;
            foreach (string kw in new[] { " order by ", " limit " })
            {
                int p = low.IndexOf(kw, StringComparison.Ordinal);
                if (p >= 0 && p < end && p > start) end = p;
            }
            where = tail[start..end].Trim();
        }
        int opos = low.IndexOf("order by ", StringComparison.Ordinal);
        if (opos >= 0)
        {
            int start = opos + 9, end = tail.Length;
            int p = low.IndexOf(" limit ", StringComparison.Ordinal);
            if (p >= 0 && p > start) end = p;
            orderBy = tail[start..end].Trim();
        }
        int lpos = low.IndexOf("limit ", StringComparison.Ordinal);
        if (lpos >= 0) limit = int.Parse(tail[(lpos + 6)..].Trim(), CultureInfo.InvariantCulture);
        return (where, orderBy, limit);
    }

    private static List<string> SplitValues(string valsStr)
    {
        var vals = new List<string>();
        var cur = new StringBuilder();
        char? inq = null;
        foreach (char ch in valsStr)
        {
            if (ch == '\'' || ch == '"')
            {
                if (inq == ch) inq = null;
                else if (inq == null) inq = ch;
                cur.Append(ch);
            }
            else if (ch == ',' && inq == null)
            {
                vals.Add(cur.ToString());
                cur.Clear();
            }
            else cur.Append(ch);
        }
        if (cur.ToString().Trim().Length > 0) vals.Add(cur.ToString());
        return vals;
    }

    public object Execute(string cmd)
    {
        cmd = cmd.Trim().TrimEnd(';');
        string low = cmd.ToLowerInvariant();

        if (low.StartsWith("create table"))
        {
            string name = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            string colsRaw = cmd[(cmd.IndexOf('(') + 1)..cmd.LastIndexOf(')')];
            var cols = new List<string>();
            string pk = null;
            foreach (string raw in colsRaw.Split(','))
            {
                string c = raw.Trim();
                int pkPos = c.ToLowerInvariant().IndexOf(" primary key", StringComparison.Ordinal);
                if (pkPos >= 0)
                {
                    c = c[..pkPos].Trim();
                    pk = c;
                }
                cols.Add(c);
            }
            CreateTable(name, cols, pk);
            return $"OK table {name} pk={pk}";
        }

        if (low.StartsWith("insert into"))
        {
            string name = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            string rest = cmd[(low.IndexOf(name, StringComparison.Ordinal) + name.Length)..].Trim();
            string colsPart = rest[(rest.IndexOf('(') + 1)..rest.IndexOf(')')];
            var cols = colsPart.Split(',').Select(c => c.Trim()).ToList();
            int valsPos = rest.ToLowerInvariant().IndexOf("values", StringComparison.Ordinal);
            string valsStr = rest[(valsPos + 6)..].Trim();
            valsStr = valsStr[(valsStr.IndexOf('(') + 1)..valsStr.LastIndexOf(')')];
            var vals = SplitValues(valsStr).Select(SqlValues.Parse).ToList();
            var row = new Row();
            for (int i = 0; i < Math.Min(cols.Count, vals.Count); i++) row.Set(cols[i], vals[i]);
            int idx = Tables[name].Insert(row);
            return $"OK inserted row {idx}";
        }

        if (low.StartsWith("select"))
        {
            int fromPos = low.IndexOf("from", StringComparison.Ordinal);
            string sel = cmd[6..fromPos].Trim();
            List<string> cols = sel == "*" ? null : sel.Split(',').Select(c => c.Trim()).ToList();
            string rest = cmd[(fromPos + 4)..].Trim();
            string lowRest = rest.ToLowerInvariant();

            int joinPos = lowRest.IndexOf(" join ", StringComparison.Ordinal);
            if (joinPos >= 0)
            {
                string left = rest[..joinPos].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                string after = rest[(joinPos + 6)..].Trim();
                int onPos = after.ToLowerInvariant().IndexOf(" on ", StringComparison.Ordinal);
                string right = after[..onPos].Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
                string rem = after[(onPos + 4)..].Trim();

                string onExpr = rem, tail = "";
                foreach (string kw in new[] { " where ", " order by ", " limit " })
                {
                    int pos = rem.ToLowerInvariant().IndexOf(kw, StringComparison.Ordinal);
                    if (pos != -1) { onExpr = rem[..pos].Trim(); tail = rem[pos..].Trim(); break; }
                }
                var onParts = onExpr.Split('=');
                string lcol = onParts[0].Trim().Split('.')[^1];
                string rcol = onParts[1].Trim().Split('.')[^1];

                var joined = new List<Row>();
                foreach (var lr in Tables[left].Rows)
                {
                    foreach (var rr in Tables[right].Rows)
                    {
                        if (!SqlValues.Equal(lr.Get(lcol), rr.Get(rcol))) continue;
                        var merged = new Row();
                        foreach (var kv in lr) merged.Set($"{left}.{kv.Key}", kv.Value);
                        foreach (var kv in rr) merged.Set($"{right}.{kv.Key}", kv.Value);
                        merged.Update(lr);
                        merged.Update(rr);
                        joined.Add(merged);
                    }
                }
                var (where, orderBy, limit) = ParseClauses(tail);
                var conds = SqlValues.ParseWhere(where);
                var res = new List<Row>();
                foreach (var r in joined)
                {
                    if (!SqlValues.Match(r, conds)) continue;
                    res.Add(cols == null || (cols.Count == 1 && cols[0] == "*")
                        ? r
                        : new Row(cols.Select(c => new KeyValuePair<string, object>(c, r.Get(c)))));
                }
                Table.ApplyOrderAndLimit(res, orderBy, limit);
                return res;
            }

            string tableName = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            var (w, ob, lim) = ParseClauses(rest);
            return Tables[tableName].Select(w, cols, ob, lim);
        }

        if (low.StartsWith("update "))
        {
            string name = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries)[1];
            string setPart = cmd[(low.IndexOf(" set ", StringComparison.Ordinal) + 5)..];
            string where = null;
            int wi = setPart.ToLowerInvariant().IndexOf(" where ", StringComparison.Ordinal);
            if (wi >= 0)
            {
                where = setPart[(wi + 7)..].Trim();
                setPart = setPart[..wi];
            }
            var patch = new Dictionary<string, object>();
            foreach (string a in setPart.Split(','))
            {
                int eq = a.IndexOf('=');
                patch[a[..eq].Trim()] = SqlValues.Parse(a[(eq + 1)..]);
            }
            return $"OK updated {Tables[name].Update(where, patch)}";
        }

        if (low.StartsWith("delete from"))
        {
            string name = cmd.Split(' ', StringSplitOptions.RemoveEmptyEntries)[2];
            string where = low.Contains("where") ? cmd[(low.IndexOf("where", StringComparison.Ordinal) + 5)..].Trim() : "";
            return $"OK deleted {Tables[name].Delete(where)}";
        }

        if (low.StartsWith("create index"))
        {
            string m = cmd[(cmd.IndexOf("on ", StringComparison.OrdinalIgnoreCase) + 3)..];
            string name = m[..m.IndexOf('(')].Trim();
            string col = m[(m.IndexOf('(') + 1)..m.IndexOf(')')].Trim();
            Tables[name].CreateIndex(col);
            return $"OK index {name}.{col}";
        }

        throw new ArgumentException($"Unsupported: {cmd}");
    }

    public void Save(string path = null)
    {
        path ??= Path;
        Directory.CreateDirectory(PathHelper.Dir(path));
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });
        writer.WriteStartObject();
        foreach (var (name, t) in Tables)
        {
            writer.WritePropertyName(name);
            writer.WriteStartObject();
            writer.WritePropertyName("columns");
            writer.WriteStartArray();
            foreach (string c in t.Columns) writer.WriteStringValue(c);
            writer.WriteEndArray();
            writer.WritePropertyName("rows");
            writer.WriteStartArray();
            foreach (var row in t.Rows)
            {
                writer.WriteStartObject();
                foreach (var kv in row)
                {
                    writer.WritePropertyName(kv.Key);
                    WriteValue(writer, kv.Value);
                }
                writer.WriteEndObject();
            }
            writer.WriteEndArray();
            writer.WritePropertyName("primary_key");
            if (t.PrimaryKey == null) writer.WriteNullValue(); else writer.WriteStringValue(t.PrimaryKey);
            writer.WritePropertyName("indexes");
            writer.WriteStartArray();
            foreach (string col in t.Indexes.Keys) writer.WriteStringValue(col);
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndObject();
    }

    private static void WriteValue(Utf8JsonWriter writer, object v)
    {
        switch (v)
        {
            case null: writer.WriteNullValue(); break;
            case bool b: writer.WriteBooleanValue(b); break;
            case long n: writer.WriteNumberValue(n); break;
            case int n: writer.WriteNumberValue(n); break;
            case double d: writer.WriteNumberValue(d); break;
            default: writer.WriteStringValue(v.ToString()); break;
        }
    }

    public void Load(string path)
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        foreach (var tableProp in doc.RootElement.EnumerateObject())
        {
            var td = tableProp.Value;
            string pk = td.TryGetProperty("primary_key", out var pkEl) && pkEl.ValueKind == JsonValueKind.String
                ? pkEl.GetString() : null;
            var columns = td.GetProperty("columns").EnumerateArray().Select(e => e.GetString()).ToList();
            var t = CreateTable(tableProp.Name, columns, pk);
            foreach (var rowEl in td.GetProperty("rows").EnumerateArray())
            {
                var row = new Row();
                foreach (var field in rowEl.EnumerateObject())
                    row.Set(field.Name, ReadValue(field.Value));
                t.Rows.Add(row);
            }
            if (td.TryGetProperty("indexes", out var idxEl))
                foreach (var e in idxEl.EnumerateArray()) t.CreateIndex(e.GetString());
        }
    }

    private static object ReadValue(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.Null => null,
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        JsonValueKind.Number => e.TryGetInt64(out long n) ? (object)n : e.GetDouble(),
        _ => e.GetString()
    };
}

internal static class PathHelper
{
    public static string Dir(string path)
    {
        string d = System.IO.Path.GetDirectoryName(path);
        return string.IsNullOrEmpty(d) ? "." : d;
    }
}

public static class Program
{
    public static int Main(string[] args)
    {
        var db = new Database();
        Console.WriteLine(db.Execute("create table users (id primary key,name,age)"));
        Console.WriteLine(db.Execute("insert into users (id,name,age) values (1,'Alice',30)"));
        Console.WriteLine(db.Execute("insert into users (id,name,age) values (2,'Bob',25)"));
        Console.WriteLine(db.Execute("insert into users (id,name,age) values (3,'Cara',30)"));
        try
        {
            Console.WriteLine(db.Execute("insert into users (id,name,age) values (1,'Dupe',99)"));
        }
        catch (Exception e)
        {
            Console.WriteLine("pk error: " + e.Message);
        }
        Console.WriteLine(db.Execute("create index on users(age)"));
        Console.WriteLine("age=30: " + SqlValues.PyRepr(db.Execute("select * from users where age=30")));
        Console.WriteLine("age>26: " + SqlValues.PyRepr(db.Execute("select name,age from users where age>26 order by -age")));
        Console.WriteLine("limit 1: " + SqlValues.PyRepr(db.Execute("select * from users order by age limit 1")));
        Console.WriteLine(db.Execute("update users set age=31 where name='Alice'"));
        Console.WriteLine("after update: " + SqlValues.PyRepr(db.Execute("select * from users where name='Alice'")));
        Console.WriteLine(db.Execute("delete from users where name='Bob'"));
        Console.WriteLine("after delete: " + SqlValues.PyRepr(db.Execute("select * from users order by id")));
        db.Execute("create table orders (oid,user_id,total)");
        db.Execute("insert into orders (oid,user_id,total) values (10,1,99)");
        db.Execute("insert into orders (oid,user_id,total) values (11,3,42)");
        Console.WriteLine("join: " + SqlValues.PyRepr(db.Execute("select name,total from users join orders on id=user_id order by total")));
        string savePath = "/tmp/opencode/toydb.json";
        db.Save(savePath);
        var db2 = new Database(savePath);
        Console.WriteLine("reloaded: " + SqlValues.PyRepr(db2.Execute("select * from users order by id")));
        Console.WriteLine("DB demo OK.");
        return 0;
    }
}
