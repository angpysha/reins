module Agentic.Tool.Tests.ReviewMarksTests

// Spec 022 step 4 (FR-028, FR-029, FR-034): which files of a round have a mark, by the rules of `reins`, those of the human, a
// finding and the handoff of an agent, and what the human reads before a destructive change. There is no database here: SQL and
// migrations are small files in the usual forms, a right and a wrong one for each rule.

open System
open System.IO
open System.Text.Json.Nodes
open Xunit
open Agentic.Tool
open Agentic.Tool.Tests.RepoChecksTests
open Agentic.Tool.Tests.ReviewPartsTests

let private now = DateTime(2026, 12, 26, 12, 0, 0, DateTimeKind.Utc)

/// A file: its path, how it was ("": not there), how it is ("": removed).
type private Change = { File: string; Before: string; After: string }

let private was (path: string) (before: string) (after: string) = { File = path; Before = before; After = after }
let private is (path: string) (after: string) = was path "" after

/// A repository whose first commit has the files as they were and whose last one as they are, a session on it, and no repo table.
let private changed (manifestBefore: string) (manifestAfter: string) (files: Change list) (f: string -> string -> unit) =
    let root = PathSafety.realPath (Directory.CreateTempSubdirectory("reins-marks-").FullName)
    try
        Registry.withStateDirectory (at root "state") (fun () ->
            let ws = at root "shop"
            makeRepo ws
            // whatever the person's own ignore file says
            write (at ws ".gitignore") "!.env*\n_code_agent/\n.specify/\n"
            if manifestBefore <> "" then write (Repos.manifestPath ws) manifestBefore
            for c in files do if c.Before <> "" then write (at ws c.File) c.Before
            commitAll ws "before"
            let start = git ws [ "rev-parse"; "HEAD" ]
            git ws [ "checkout"; "-q"; "-b"; "work" ] |> ignore
            HubDataTests.paused ws session
            HubDataTests.writeLock ws (HubDataTests.lock ws session [ "review-impl", "2026-11-01T09:30:00Z" ])
            if manifestAfter <> "" then write (Repos.manifestPath ws) manifestAfter
            for c in files do if c.After = "" then File.Delete(at ws c.File) else write (at ws c.File) c.After
            commitAll ws "after"
            f ws start)
    finally TestHelpers.deleteTree root

let private openAt (ws: string) (start: string) : string = ok ws [ "open"; session; "--base"; start ]

let private marksNow (ws: string) : ReviewMarks.Marks =
    match ReviewStore.latestRound ws session |> Result.map (ReviewMarks.read ws session) with
    | Ok(Some(Ok m)) -> m
    | other -> failwith $"{other}"

let private looked (files: Change list) : ReviewMarks.Marks =
    let mutable found: ReviewMarks.Marks = { Files = Map.empty; Notes = [] }
    changed "" "" files (fun ws start ->
        openAt ws start |> ignore
        found <- marksNow ws)
    found

let private kindsIn (m: ReviewMarks.Marks) (path: string) : string list = m.Files.TryFind path |> Option.map ReviewMarks.kindsOf |> Option.defaultValue []
let private mark (m: ReviewMarks.Marks) (path: string) (kind: string) : ReviewMarks.Mark = m.Files[path] |> List.find (fun x -> x.Kind = kind)

/// Every file has the kinds beside it, "" for none, and what it says holds the text.
let private hasKinds (cases: (Change * string * string) list) =
    let m = looked [ for c, _, _ in cases -> c ]
    let wrong =
        [ for c, kinds, says in cases do
              let found = String.Join(", ", kindsIn m c.File)
              let said = m.Files.TryFind c.File |> Option.map (List.map ReviewMarks.textOf >> String.concat " | ") |> Option.defaultValue ""
              if found <> kinds || not (said.Contains(says, StringComparison.Ordinal)) then $"{c.File}: '{found}' and not '{kinds}'; {said}" ]
    Assert.True(wrong.IsEmpty, String.Join("\n", wrong))

// ---------------------------------------------------------------------------
// SQL
// ---------------------------------------------------------------------------

[<Fact>]
let ``SQL that takes data away is destructive, in every form a database takes, and SQL that does not is none`` () =
    hasKinds
        [ is "db/a1.sql" "drop\n  table\n  if exists\n  orders;\n", "destructive", "the table 'orders' and its rows (line 1)"
          is "db/a2.sql" "DROP TABLE a, \"b\", [c], d;\n", "destructive", "the tables 'a', 'b', 'c', 'd' and their rows"
          is "db/a3.sql" "ALTER TABLE orders\n  ADD note text,\n  DROP COLUMN total;\n", "destructive", "the column 'total' of 'orders' and what every row has in it (line 3)"
          is "db/a4.sql" "alter table orders drop total;", "destructive", "the column 'total' of 'orders'"
          is "db/a5.sql" "TRUNCATE orders;", "destructive", "every row of 'orders'"
          is "db/a6.sql" "Drop Schema shop cascade;\nDROP DATABASE shop;\n", "destructive", "the schema 'shop' and all that is in it; the database 'shop'"
          is "db/a7.sql" "DELETE FROM orders\n;\nSELECT 1 FROM x WHERE a = 1;\n", "destructive", "the rows of 'orders': the statement has no WHERE"
          // no sign ends the first statement
          is "db/a8.sql" "DELETE FROM orders\nDELETE FROM carts WHERE id = 1\n", "destructive", "the rows of 'orders'"
          is "db/a9.sql" "UPDATE public.orders AS o\nSET total = 0;\n", "destructive", "what was in every row of 'public.orders'"
          is "db/b1.sql" "DELETE FROM orders WHERE 1 = 1;", "destructive", "no WHERE"
          // the WHERE is of the part before, or of one inside
          is "db/b2.sql" "WITH old AS (SELECT id FROM orders WHERE age > 9)\nDELETE FROM orders;\n", "destructive", "'orders'"
          is "db/b3.sql" "DELETE FROM orders USING (SELECT id FROM x WHERE a = 1) s;", "destructive", "'orders'"
          is "db/b4.sql" "WITH gone AS (DELETE FROM orders RETURNING id) SELECT * FROM gone WHERE id > 3;", "destructive", "'orders'"
          is "db/b5.sql" "DELETE orders;", "destructive", "'orders'"
          is "db/b6.sql" "DO $$ BEGIN\n  EXECUTE 'DROP TABLE orders';\nEND $$;\n", "destructive", "'orders'"
          is "db/b7.sql" "/*!40000 DROP TABLE orders */;\n", "destructive", "'orders'"
          is "db/b8.sql" "DROP/* a */TABLE -- why\n orders;", "destructive", "'orders'"
          // a return alone ends the comment for the database
          is "db/b9.sql" "-- tidy\rDROP TABLE orders;\n", "destructive", "'orders'"
          is "db/c1.sql" "GRANT SELECT ON orders TO reporting;", "access", "it changes rights: GRANT SELECT ON orders TO"
          is "db/c2.sql" "revoke all on orders from public;", "access", "it changes rights"
          is "db/c3.sql" "GRANT admin TO bob;", "access", "it changes rights"
          // none of these takes data away
          is "db/n1.sql" "-- DROP TABLE orders;\n/* DELETE FROM orders; */\nSELECT 1;\n", "", ""
          is "db/n2.sql" "INSERT INTO log (text) VALUES ('DROP TABLE orders; it''s only a text');\n", "", ""
          is "db/n3.sql" "WITH old AS (SELECT id FROM orders)\nDELETE FROM orders\n  WHERE id IN (SELECT id FROM old);\n", "", ""
          is "db/n4.sql" "UPDATE orders\n SET total = 0\n WHERE id = 3;\n", "", ""
          is "db/n5.sql" "CREATE TABLE orders (id int REFERENCES carts ON DELETE CASCADE ON UPDATE CASCADE);\n", "", ""
          is "db/n6.sql" "INSERT INTO a (id) VALUES (1) ON CONFLICT (id) DO UPDATE SET n = 2;\n", "", ""
          is "db/n7.sql" "ALTER TABLE orders ALTER COLUMN total DROP NOT NULL, DROP CONSTRAINT c1;\nDROP INDEX i1;\nDROP VIEW v1;\n", "", ""
          is "db/n8.sql" "SELECT TRUNCATE(total, 2) FROM orders;\n", "", ""
          is "db/n9.sql" "DROP TABLE #work;\nDROP TEMPORARY TABLE work;\nDELETE FROM #work;\n", "", ""
          is "db/m1.sql" "CREATE TRIGGER t AFTER DELETE ON orders FOR EACH ROW EXECUTE FUNCTION f();\n", "", "" ]

[<Fact>]
let ``everything that is lost is named, however much it is`` () =
    let drops = String.Join("\n", [ for i in 1..12 -> $"DROP TABLE t{i};" ]) + "\nDROP TABLE @last;\n"
    let said = (mark (looked [ is "db/a.sql" drops ]) "db/a.sql" "destructive").Why
    for i in 1..12 do Assert.Contains($"'t{i}'", said)
    Assert.Contains("@last", said)
    Assert.DoesNotContain(" more", said)
    // more than anybody reads in one line: the file itself is the list
    let many = String.Join("\n", [ for i in 1..60 -> $"DROP TABLE t{i};" ])
    Assert.EndsWith("; and 10 more, all of them in the file", (mark (looked [ is "db/b.sql" many ]) "db/b.sql" "destructive").Why)

[<Fact>]
let ``SQL in the strings of a program counts, the words of a program and its comments do not`` () =
    hasKinds
        [ is "src/A1.cs" "db.Execute(\"delete from orders\");\n", "destructive", "'orders'"
          is "src/A2.cs" "db.Execute(\"DELETE FROM orders \" +\n    \"WHERE id = @id\");\n", "", ""
          is "src/A3.cs" "db.Execute(@\"\n  DELETE\n  FROM orders\n\");\nvar x = from o in orders where o.Id == 1 select o;\n", "destructive", "'orders': the statement has no WHERE (line 2)"
          is "src/A4.ts" "await db.query(`UPDATE orders\n  SET total = 0\n  WHERE id = ${id}`)\n", "", ""
          is "src/A5.ts" "await db.query(`UPDATE orders SET total = 0`)\n// WHERE id = 1\n", "destructive", "'orders'"
          is "src/A6.py" "cur.execute('''\nDROP TABLE orders\n''')\n", "destructive", "'orders'"
          is "src/A7.py" "# cur.execute('DROP TABLE orders')\nx = 1\n", "", ""
          is "src/A8.fs" "let sql = \"\"\"TRUNCATE TABLE orders\"\"\"\n(* \"DROP TABLE orders\" *)\n", "destructive", "every row of 'orders'"
          is "src/A9.js" "db.query(\"DELETE FROM \" + table + \" WHERE id = 1\");\n", "", ""
          is "src/B1.js" "db.query(\"DELETE FROM \" + table);\n", "destructive", "it has no WHERE: DELETE FROM table"
          is "src/B2.sh" "psql <<SQL\nDROP TABLE orders;\nSQL\n", "destructive", "'orders'"
          is "src/B3.cs" "// DROP TABLE orders\nvar text = \"Delete the item from the cart?\";\n", "", ""
          is "src/B4.fs" "let quote = '\"'\nlet sql = \"DROP TABLE orders\"\n", "destructive", "'orders'"
          is "deploy" "#!/bin/sh\npsql -c 'DROP TABLE orders'\n", "destructive", "'orders'" ]

[<Fact>]
let ``signs of a comment inside a text of SQL hide nothing`` () =
    hasKinds
        [ is "db/a1.sql" "INSERT INTO t VALUES ('see http://x--y'), ('--'); DROP TABLE users;\n", "destructive", "'users'"
          is "db/a2.sql" "INSERT INTO allowed VALUES ('image/*');\nDROP TABLE users;\n", "destructive", "'users'"
          is "db/a3.sql" "UPDATE prices SET currency = 'it''s --' WHERE id = 1; DELETE FROM orders;\n", "destructive", "'orders'"
          is "db/a4.sql" "ALTER TABLE \"a--b\" ADD c int; DROP TABLE \"/*\";\n", "destructive", "the table '/*'"
          is "db/a5.sql" "CREATE FUNCTION f() RETURNS void AS $body$\n  -- it's old\n  DELETE FROM orders;\n$body$ LANGUAGE sql;\n", "destructive", "'orders'"
          is "db/a6.sql" "INSERT INTO t VALUES ('one\n/* two', 3); DROP TABLE users;\n", "destructive", "'users'"
          // where the reading ends in something open, nothing is hidden
          is "db/b1.sql" "INSERT INTO t VALUES ('it\\'s'); SELECT '--'; DROP TABLE users;\n", "destructive", "'users'"
          is "db/b2.sql" "SELECT 1; /* open\nDROP TABLE users;\n", "destructive", "'users'"
          is "db/b3.sql" "SELECT 'open;\n-- x\nDROP TABLE users;\n", "destructive", "'users'"
          is "db/b4.sql" "SELECT $a$ it's $a$; DROP TABLE users; -- it's\n", "destructive", "'users'"
          is "db/b5.sql" "INSERT INTO t VALUES (1) # don't\n; DROP TABLE users;\n# can't\n", "destructive", "'users'"
          is "db/b6.sql" "SELECT 5 --1; DROP TABLE users;\n", "destructive", "'users'"
          is "db/b7.sql" "SELECT [it's] FROM a; DROP TABLE users; SELECT [it's] FROM a;\n", "destructive", "'users'"
          // and a comment stays one
          is "db/n1.sql" "INSERT INTO t VALUES ('a', 'it''s'); -- DROP TABLE users;\n/* DROP TABLE a; */\n", "", ""
          is "db/n2.sql" "INSERT INTO t VALUES ('first\nDROP TABLE users;\nlast');\n", "", "" ]

[<Fact>]
let ``a statement of SQL ends where the next one begins, also without a sign between them`` () =
    hasKinds
        [ is "db/a1.sql" "DELETE FROM orders\nSELECT 1 FROM x WHERE id = 1\n", "destructive", "'orders'"
          is "db/a2.sql" "DELETE FROM orders\nSET @n = (SELECT 1)\nSELECT 1 FROM x WHERE id = 1\n", "destructive", "'orders'"
          is "db/a3.sql" "UPDATE orders\nSET total = 0\nIF EXISTS (SELECT 1 FROM x)\nSELECT 1 FROM x WHERE id = 1\n", "destructive", "'orders'"
          is "db/a4.sql" "DELETE FROM orders\nWITH a AS (SELECT 1 AS id)\nSELECT id FROM a WHERE id = 1\n", "destructive", "'orders'"
          is "db/a5.sql" "DELETE FROM orders\nPRINT 'x'\nBEGIN\nSELECT 1 FROM x WHERE id = 1\nEND\n", "destructive", "'orders'"
          is "db/a6.sql" "SELECT 1\nDELETE orders\n", "destructive", "'orders'"
          is "db/a7.sql" "INSERT INTO log VALUES ('x')\nEXEC('DROP TABLE orders')\n", "destructive", "'orders'"
          is "db/n1.sql" "UPDATE orders\nSET total = 0\nWHERE id = 1\n", "", ""
          is "db/n2.sql" "UPDATE orders\nSET total =\nIF(a, 1, 2)\nWHERE id = 1\n", "", ""
          is "db/n3.sql" "INSERT INTO a (id)\nSELECT id\nFROM b\nWHERE id = 1\n", "", ""
          is "db/n4.sql" "DELETE FROM orders\nWITH (ROWLOCK)\nWHERE id IN (\nSELECT id FROM b)\n", "", ""
          is "db/n5.sql" "CREATE TABLE a (id int REFERENCES b ON UPDATE\nSET NULL ON\nDELETE CASCADE);\nCREATE TRIGGER t AFTER INSERT OR\nDELETE ON a FOR EACH ROW EXECUTE FUNCTION f();\n", "", "" ]

/// What a file says is lost, each with its line: all of it, so that a wrong name or a missing one is seen.
let private losses (cases: (string * string * string list) list) =
    let wrong =
        [ for path, text, wanted in cases do
              let found = [ for h in (MarkRules.inText path text).Hits do if h.Kind = "destructive" then $"{h.From}: {h.Why}" ]
              if found <> wanted then $"""{text.Trim()}\n    {String.Join("\n    ", found)}\n  and not\n    {String.Join("\n    ", wanted)}""" ]
    Assert.True(wrong.IsEmpty, String.Join("\n", wrong))

let private column (line: int) (name: string) = $"{line}: the column {name} of 'a' and what every row has in it"
let private columns (line: int) (names: string) = $"{line}: the columns {names} of 'a' and what every row has in them"

[<Fact>]
let ``every column that goes is named, and no word of the statement is taken for one`` () =
    losses
        [ "1.sql", "ALTER TABLE a DROP COLUMN b, DROP COLUMN c;", [ column 1 "'b'"; column 1 "'c'" ]
          "2.sql", "ALTER TABLE a\n  DROP COLUMN b,\n  DROP COLUMN c,\n  ADD COLUMN d int;", [ column 2 "'b'"; column 3 "'c'" ]
          "3.sql", "alter table a drop column b, drop column c, drop column d;", [ column 1 "'b'"; column 1 "'c'"; column 1 "'d'" ]
          "4.sql", "ALTER TABLE a DROP COLUMN IF EXISTS b, DROP COLUMN IF EXISTS c;", [ column 1 "'b'"; column 1 "'c'" ]
          "5.sql", "ALTER TABLE a DROP COLUMN IF EXISTS b CASCADE,\n  DROP COLUMN c RESTRICT;", [ column 1 "'b'"; column 2 "'c'" ]
          "6.sql", "ALTER TABLE a DROP b, DROP c;", [ column 1 "'b'"; column 1 "'c'" ]
          "7.sql", "ALTER TABLE a DROP COLUMN b, c;", [ columns 1 "'b', 'c'" ]
          "8.sql", "ALTER TABLE a DROP COLUMN b, COLUMN c;", [ columns 1 "'b', 'c'" ]
          "9.sql", "ALTER TABLE a DROP (b, c);", [ columns 1 "'b', 'c'" ]
          "10.sql", "ALTER TABLE a DROP CONSTRAINT k, COLUMN b;", [ column 1 "'b'" ]
          "11.sql", "ALTER TABLE a DROP COLUMN b, CONSTRAINT k;", [ column 1 "'b'" ]
          "12.sql", "ALTER TABLE a DROP COLUMN b, DROP CONSTRAINT k, DROP INDEX i, DROP PRIMARY KEY, DROP COLUMN c;", [ column 1 "'b'"; column 1 "'c'" ]
          "13.sql", "ALTER TABLE a DROP COLUMN \"b c\", DROP COLUMN [d], DROP COLUMN `e`;", [ column 1 "'b c'"; column 1 "'d'"; column 1 "'e'" ]
          "14.sql", "ALTER TABLE a DROP COLUMN \"add\", DROP COLUMN c;", [ column 1 "'add'"; column 1 "'c'" ]
          "15.sql", "ALTER TABLE a DROP COLUMN b, c\nGO\n", [ columns 1 "'b', 'c'" ]
          for i, action in
              [ "ADD COLUMN c int"; "ADD c int"; "ADD\n    c int"; "ALTER COLUMN c SET NOT NULL"; "RENAME COLUMN c TO d"; "RENAME TO d"; "MODIFY c int"; "MODIFY COLUMN c int"; "CHANGE c d int"
                "SET (fillfactor = 70)"; "SET SCHEMA s"; "ENGINE = InnoDB"; "ALGORITHM=INPLACE, LOCK=NONE"; "OWNER TO bob"; "VALIDATE CONSTRAINT k"; "CONVERT TO CHARACTER SET utf8"; "ENABLE ROW LEVEL SECURITY" ]
              |> List.indexed do
              $"x{i}.sql", $"ALTER TABLE a DROP COLUMN b, {action};", [ column 1 "'b'" ]
              $"y{i}.sql", $"ALTER TABLE a\n  DROP COLUMN b,\n  {action}\n;\nSELECT 1;", [ column 2 "'b'" ]
              $"z{i}.sql", $"ALTER TABLE a {action}, DROP COLUMN b;", [ column (if action.Contains "\n" then 2 else 1) "'b'" ] ]

[<Fact>]
let ``a DROP that takes no column names none, and one that takes something else says what`` () =
    let named (text: string) = $"1: what this statement names: {text}"
    losses
        [ // of one column: what it is, and not the column
          for i, what in
              List.indexed
                  [ "ALTER COLUMN x DROP DEFAULT"; "ALTER COLUMN x DROP EXPRESSION"; "ALTER COLUMN x DROP EXPRESSION IF EXISTS"; "ALTER COLUMN x DROP IDENTITY"; "ALTER COLUMN x DROP IDENTITY IF EXISTS"
                    "ALTER COLUMN x DROP NOT NULL"; "ALTER x DROP DEFAULT"; "ALTER x DROP NOT NULL"; "ALTER \"x y\" DROP DEFAULT"; "ALTER COLUMN x DROP MASKED"; "ALTER COLUMN x DROP ROWGUIDCOL"
                    "ALTER COLUMN x DROP PERSISTED"; "ALTER COLUMN x DROP SPARSE"; "ALTER COLUMN x DROP NOT FOR REPLICATION"; "ALTER (x DROP DEFAULT, y DROP NOT NULL)"; "ALTER COLUMN x DROP DEFAULT, COLUMN y DROP DEFAULT" ] do
              $"a{i}.sql", $"ALTER TABLE a {what};", []
              $"b{i}.sql", $"ALTER TABLE a {what}, DROP COLUMN b, {what};", [ column 1 "'b'" ]
              $"c{i}.sql", $"ALTER TABLE a DROP b, {what}, DROP c;", [ column 1 "'b'"; column 1 "'c'" ]
          "d1.sql", "ALTER TABLE a ALTER COLUMN x DROP DEFAULT, ALTER COLUMN y DROP NOT NULL, ALTER z DROP IDENTITY, DROP masked;", [ column 1 "'masked'" ]
          "d2.sql", "ALTER TABLE a DROP COLUMN alter, DROP b;", [ column 1 "'alter'"; column 1 "'b'" ]
          // without a comma it is a part of its own
          "d3.sql", "ALTER TABLE a ALTER COLUMN x DROP DEFAULT DROP COLUMN b;", [ column 1 "'b'" ]
          "d4.js", "db.query('ALTER TABLE a ALTER COLUMN x DROP DEFAULT, DROP COLUMN b')\n", [ column 1 "'b'" ]
          // no column of its own
          "e1.sql", "ALTER TABLE a DROP UNUSED COLUMNS;", [ "1: the columns of 'a' that are marked as unused and what every row has in them" ]
          "e2.sql", "ALTER TABLE a DROP SYSTEM VERSIONING;", [ "1: the old versions of the rows of 'a' that its system versioning kept" ]
          "e3.sql", "ALTER TABLE a DROP CLUSTERING KEY;", []
          "e4.sql", "ALTER TABLE a DROP COLUMN b, DROP CLUSTERING KEY, DROP SYSTEM VERSIONING;", [ column 1 "'b'"; "1: the old versions of the rows of 'a' that its system versioning kept" ]
          "e5.sql", "ALTER TABLE a DROP system, DROP unused, DROP clustering;", [ column 1 "'system'"; column 1 "'unused'"; column 1 "'clustering'" ]
          "e6.sql", "ALTER TABLE ${t} DROP UNUSED COLUMNS;", [ named "ALTER TABLE ${t} DROP UNUSED COLUMNS" ]
          // in a text or in a name
          "f1.sql", "ALTER TABLE a ADD CONSTRAINT ck CHECK (note <> 'drop column z');", []
          "f2.sql", "ALTER TABLE a ADD c text DEFAULT 'drop z', DROP COLUMN b, ADD d text DEFAULT 'drop y';", [ column 1 "'b'" ]
          "f3.sql", "ALTER TABLE a DROP COLUMN \"drop\";", [ column 1 "'drop'" ]
          "f4.sql", "ALTER TABLE a DROP COLUMN select_, DROP COLUMN \"drop\", DROP [drop], DROP `drop it`;", [ column 1 "'select_'"; column 1 "'drop'"; column 1 "'drop'"; column 1 "'drop it'" ]
          "f5.sql", "ALTER TABLE a ADD c text DEFAULT '', DROP COLUMN b, ADD d text DEFAULT '';", [ column 1 "'b'" ]
          "f6.sql", "ALTER TABLE a ADD c text DEFAULT 'it''s', DROP COLUMN b, ADD d text DEFAULT 'x';", [ column 1 "'b'" ]
          "f7.js", "db.query(\"ALTER TABLE a ADD CHECK (note <> 'drop column z'), DROP COLUMN b\")\n", [ column 1 "'b'" ]
          "f8.sql", "EXECUTE 'ALTER TABLE a ALTER c SET DEFAULT '''', DROP COLUMN b';", [ column 1 "'b'" ]
          "f9.sql", "ALTER TABLE a DROP COLUMN (b, c);", [ columns 1 "'b', 'c'" ] ]
    // where the sign that ends a text cannot be told, the DROP is not passed over
    Assert.Contains("'b'", String.Join("\n", [ for h in (MarkRules.inText "g.sql" "ALTER TABLE a ADD c text DEFAULT 'it\\'s', DROP COLUMN b, ADD d text DEFAULT 'x';").Hits -> h.Why ]))

[<Fact>]
let ``a hint, a partition and the DELETE of an ALTER TABLE do not hide what reaches every row`` () =
    let every = "1: what was in every row of 'orders': the statement has no WHERE"
    let reached (text: string) = $"1: every row that this statement reaches, it has no WHERE: {text}"
    let what (text: string) = $"1: what was in every row that this statement reaches, it has no WHERE: {text}"
    let named (text: string) = $"1: what this statement names: {text}"
    losses
        [ for i, hint in List.indexed [ "WITH (TABLOCK)"; "WITH (INDEX(ix), TABLOCK)"; "(TABLOCK)"; "USE INDEX (ix)"; "INDEXED BY ix"; "NOT INDEXED" ] do
              $"a{i}.sql", $"UPDATE orders {hint} SET a = 1;", [ every ]
              $"b{i}.sql", $"UPDATE orders {hint} SET a = 1 WHERE id = 1;", []
          "c1.sql", "UPDATE orders PARTITION (p1) SET a = 1;", [ what "UPDATE orders PARTITION (p1) SET a = 1" ]
          "c2.sql", "UPDATE orders PARTITION (p1, p2) AS o SET a = 1;", [ what "UPDATE orders PARTITION (p1, p2) AS o SET a = 1" ]
          "c3.sql", "DELETE FROM orders PARTITION (p1);", [ reached "DELETE FROM orders PARTITION (p1)" ]
          "c4.sql", "DELETE FROM orders WITH (TABLOCK);", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "d1.sql", "ALTER TABLE a DROP PARTITION p1, p2;", [ "1: the partitions 'p1', 'p2' and all that is in them" ]
          "d2.sql", "ALTER TABLE a DROP PARTITION (dt='2020-01-01'), PARTITION (dt='2020-01-02');", [ named "DROP PARTITION (dt='2020-01-01'), PARTITION (dt='2020-01-02')" ]
          "d3.sql", "ALTER TABLE a DROP IF EXISTS PARTITION (dt='2020-01-01');", [ named "DROP IF EXISTS PARTITION (dt='2020-01-01')" ]
          "d4.sql", "ALTER TABLE a DROP PARTITION FOR (5);", [ named "DROP PARTITION FOR (5)" ]
          "d5.sql", "ALTER TABLE a DROP PARTITION '2020-01';", [ named "DROP PARTITION '2020-01'" ]
          "d6.sql", "ALTER TABLE a DROP PARTITION ID '2020-01';", [ named "DROP PARTITION ID '2020-01'" ]
          "d7.sql", "ALTER TABLE a DROP PARTITION IF EXISTS '2020-01';", [ named "DROP PARTITION IF EXISTS '2020-01'" ]
          "d8.sql", "ALTER TABLE a DROP SUBPARTITION p1;", [ named "DROP SUBPARTITION p1" ]
          "d9.sql", "ALTER TABLE a DROP PARTITIONS p1, p2;", [ named "DROP PARTITIONS p1, p2" ]
          "e1.sql", "ALTER TABLE a DROP partition;", [ column 1 "'partition'" ]
          "e2.sql", "ALTER TABLE a DROP DETACHED PARTITION '2020-01';", [ named "DROP DETACHED PARTITION '2020-01'" ]
          "f1.sql", "ALTER TABLE orders DELETE;", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "f2.sql", "ALTER TABLE orders DELETE WHERE 1;", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "f3.sql", "ALTER TABLE orders ON CLUSTER c DELETE WHERE 1 = 1;", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "f4.sql", "ALTER TABLE orders DELETE WHERE id = 1;", []
          "f5.sql", "ALTER TABLE orders\n  DELETE WHERE 1;", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "f6.sql", "DELETE FROM orders WHERE 1;", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "g1.js", "log('update the list (see below) set it')\n", [] ]

[<Fact>]
let ``what is lost names the table as the statement does, or shows the statement when the name is not certain`` () =
    let table (name: string) = $"1: the table {name} and its rows"
    let rows (name: string) = $"1: the rows of {name}: the statement has no WHERE"
    let every (name: string) = $"1: what was in every row of {name}: the statement has no WHERE"
    losses
        [ "a1.sql", "DROP TABLE a, b, c;", [ "1: the tables 'a', 'b', 'c' and their rows" ]
          "a2.sql", "DROP TABLE IF EXISTS s.a,\n  s.\"b c\" CASCADE;", [ "1: the tables 's.a', 's.b c' and their rows" ]
          "a3.sql", "DROP TABLE dbo . orders;", [ table "'dbo.orders'" ]
          "a4.sql", "DROP TABLE [dbo] . [my orders];", [ table "'dbo.my orders'" ]
          "a5.sql", "DROP TABLE a\nGO\nSELECT 1", [ table "'a'" ]
          "a6.sql", "TRUNCATE TABLE a, s.b RESTART IDENTITY;", [ "1: every row of 'a', 's.b'" ]
          "a7.sql", "TRUNCATE a;", [ "1: every row of 'a'" ]
          "a8.sql", "ALTER TABLE s . a DROP COLUMN b;", [ "1: the column 'b' of 's.a' and what every row has in it" ]
          "a9.sql", "DROP SCHEMA a, b;", [ "1: the schemas 'a', 'b' and all that is in them" ]
          "b1.sql", "DROP USER 'bob'@'localhost';", [ "1: what this statement names: DROP USER 'bob'@'localhost'" ]
          "b2.sql", "EXECUTE format('DROP TABLE %I', t);", [ "1: what this statement names: DROP TABLE %I" ]
          "b3.sql", "DROP TABLE :name;", [ "1: what this statement names: DROP TABLE :name" ]
          "b4.sql", "DELETE FROM shop_${ENV}.orders;", [ "1: every row that this statement reaches, it has no WHERE: DELETE FROM shop_${ENV}.orders" ]
          "b5.sql", "ALTER TABLE a DROP COLUMN $(col);", [ "1: what this statement names: DROP COLUMN $(col)" ]
          "c1.sql", "DELETE FROM orders AS o;", [ rows "'orders'" ]
          "c2.sql", "DELETE o FROM orders o;", [ rows "'orders'" ]
          "c3.sql", "DELETE o FROM customers c JOIN orders o ON o.c = c.id;", [ "1: every row that this statement reaches, it has no WHERE: DELETE o FROM customers c JOIN orders o ON o.c = c.id" ]
          "c4.sql", "DELETE a, b FROM a JOIN b ON a.id = b.id;", [ "1: every row that this statement reaches, it has no WHERE: DELETE a, b FROM a JOIN b ON a.id = b.id" ]
          "c5.sql", "UPDATE o SET total = 0 FROM orders o;", [ "1: what was in every row that this statement reaches, it has no WHERE: UPDATE o SET total = 0 FROM orders o" ]
          "c6.sql", "UPDATE orders SET total = (SELECT max(x) FROM y);", [ every "'orders'" ]
          "d1.js", "db.query('DROP TABLE ' + name)\n", [ "1: what this statement names: DROP TABLE name" ]
          "d2.js", "db.query('DROP TABLE orders')\n", [ table "'orders'" ] ]

[<Fact>]
let ``a name that the program puts in is shown as a part of the statement, and the statement is not missed`` () =
    let reached (text: string) = $"1: every row that this statement reaches, it has no WHERE: {text}"
    let named (text: string) = $"1: what this statement names: {text}"
    losses
        [ "a1.sql", "DO $$ BEGIN EXECUTE 'DROP TABLE ' || quote_ident(t); END $$;", [ named "DROP TABLE quote_ident(t)" ]
          "a2.sql", "DO $$ BEGIN EXECUTE 'DELETE FROM ' || t; END $$;", [ reached "DELETE FROM t" ]
          "a3.sql", "EXEC('DROP TABLE ' + @t)", [ named "DROP TABLE @t" ]
          "a4.sql", "EXEC('DROP TABLE [' + @t + ']; DROP TABLE b')", [ named "DROP TABLE [ @t ]"; "1: the table 'b' and its rows" ]
          "a5.sql", "EXEC(N'DELETE FROM ' + @t + N'; SELECT 1 WHERE 1 = 2')", [ reached "DELETE FROM @t" ]
          "a6.sql", "EXECUTE 'DROP TABLE ' || 'orders';", [ "1: the table 'orders' and its rows" ]
          "a7.sql", "EXECUTE 'ALTER TABLE a DROP COLUMN ' || c;", [ named "DROP COLUMN c" ]
          "b1.cs", "db.Execute(\"ALTER TABLE a DROP COLUMN \" + c);\n", [ named "DROP COLUMN c" ]
          "b2.js", "db.query('DROP TABLE \"' + t + '\"')\n", [ named "DROP TABLE \"t\"" ]
          "b3.js", "db.query('DROP TABLE a, ' + t)\n", [ named "DROP TABLE a, t" ]
          "b4.ts", "db.query('DROP TABLE \\\n  orders')\n", [ "1: the table 'orders' and its rows" ]
          "c1.sql", "ALTER TABLE a TRUNCATE PARTITION p1;", [ named "TRUNCATE PARTITION p1" ]
          "c2.sql", "INSERT OVERWRITE DIRECTORY '/x' SELECT 1;", [ "1: all that is in the folder that this INSERT OVERWRITE DIRECTORY names" ]
          // the statement has its WHERE in the part after the name, or only stores the text
          "n1.sql", "EXECUTE 'DELETE FROM ' || t || ' WHERE id = 1';", []
          "n2.sql", "INSERT INTO log VALUES ('DROP TABLE ' || t);", []
          "n3.sql", "SELECT 'DELETE FROM ' || t;\nSELECT 'it''s' || a || 'DROP TABLE b';", [] ]

[<Fact>]
let ``more forms that touch every row are destructive, and the line is that of the statement`` () =
    let reaches (line: int) (what: string) (text: string) = $"{line}: {what}, it has no WHERE: {text}"
    let updated, gone = "what was in every row that this statement reaches", "every row that this statement reaches"
    losses
        [ "a1.sql", "UPDATE orders o JOIN x ON x.id = o.id SET o.total = 0;", [ reaches 1 updated "UPDATE orders o JOIN x ON x.id = o.id SET o.total = 0" ]
          "a2.sql", "SELECT 1;\nUPDATE orders o\nLEFT JOIN x ON x.id = o.id\nSET o.total = 0;", [ reaches 2 updated "UPDATE orders o LEFT JOIN x ON x.id = o.id SET o.total = 0" ]
          "a3.sql", "UPDATE orders o, x SET o.total = 0;", [ reaches 1 updated "UPDATE orders o, x SET o.total = 0" ]
          "a4.sql", "INSERT OVERWRITE TABLE orders SELECT * FROM x WHERE a = 1;", [ "1: the rows that are in 'orders' now: it writes over them" ]
          "a5.sql", "INSERT OVERWRITE INTO s.orders SELECT 1;", [ "1: the rows that are in 's.orders' now: it writes over them" ]
          "a6.sql", "INSERT OVERWRITE orders PARTITION (d = 1) SELECT 1;", [ "1: the rows that are in 'orders' now: it writes over them" ]
          "a7.sql", "PRINT 'go' EXEC('DROP TABLE orders')", [ "1: the table 'orders' and its rows" ]
          "a8.sql", "INSERT INTO log VALUES ('x') EXECUTE (N'DROP TABLE orders')", [ "1: the table 'orders' and its rows" ]
          "a9.sql", "SELECT 'x' EXEC sp_executesql N'DELETE FROM orders'", [ "1: the rows of 'orders': the statement has no WHERE" ]
          "b1.sql", "DELETE FROM a SELECT 1 FROM b WHERE c = 2", [ "1: the rows of 'a': the statement has no WHERE" ]
          "b2.sql", "IF 1 = 1 DELETE FROM a ELSE SELECT 1 FROM b WHERE c = 2", [ "1: the rows of 'a': the statement has no WHERE" ]
          "b3.sql", "DELETE FROM a DELETE FROM b WHERE c = 2", [ "1: the rows of 'a': the statement has no WHERE" ]
          "b4.sql", "UPDATE a SET b = 1 SELECT 1 FROM b WHERE c = 2", [ "1: what was in every row of 'a': the statement has no WHERE" ]
          "b5.sql", "IF 1 = 1 UPDATE a SET b = 1 ELSE SELECT 1 FROM b WHERE c = 2", [ "1: what was in every row of 'a': the statement has no WHERE" ]
          "b6.sql", "SELECT 1;\n\nDELETE orders;\n", [ "3: the rows of 'orders': the statement has no WHERE" ]
          "b7.sql", "BEGIN\n  DELETE orders\nEND\n", [ "2: the rows of 'orders': the statement has no WHERE" ]
          // none of these touches every row
          "n1.sql", "UPDATE a SET b = CASE WHEN c = 1 THEN 2 ELSE 3 END WHERE id = 1;", []
          "n2.sql", "UPDATE orders o JOIN x ON x.id = o.id SET o.total = 0 WHERE o.id = 1;", []
          "n3.sql", "UPDATE a, b SET a.x = 1 WHERE a.id = b.id;", []
          "n4.sql", "UPDATE a SET b = INSERT(b, 1, 2, 'x'), c = TRUNCATE(c, 2) WHERE id = 1;", []
          "n5.sql", "DELETE FROM a WHERE id IN (SELECT id FROM b);", []
          "n6.sql", "INSERT INTO faq VALUES ('How to EXEC', 'DROP TABLE x');", []
          "n7.js", "say('Update the list, then set a name')\nsay('update your profile, your name set to x')\n", [] ]

[<Fact>]
let ``other forms that take data away are known too`` () =
    hasKinds
        [ is "db/a1.sql" "CREATE OR REPLACE TABLE orders (id int);\n", "destructive", "the table 'orders'"
          is "db/a2.sql" "MERGE INTO orders o USING fresh f ON o.id = f.id\nWHEN MATCHED THEN UPDATE SET total = f.total\nWHEN NOT MATCHED BY SOURCE THEN DELETE;\n", "destructive", "MERGE"
          is "db/a3.sql" "DROP MATERIALIZED VIEW totals;\n", "destructive", "'totals'"
          is "db/a4.sql" "DROP USER bob;\nDROP ROLE admin;\n", "destructive", "'bob'"
          is "db/a5.sql" "DROP OWNED BY bob;\n", "destructive", "'bob'"
          is "db/a6.ddl" "DROP TABLE orders;\n", "destructive", "'orders'"
          is "db/n1.sql" "MERGE INTO orders o USING fresh f ON o.id = f.id\nWHEN MATCHED THEN UPDATE SET total = f.total;\nDROP VIEW v;\n", "", ""
          is "ops/a1.sh" "git push origin :old\n", "destructive", "commits on the server"
          is "ops/a2.sh" "git push origin --delete old\n", "destructive", "commits on the server"
          is "ops/a3.sh" "ls /srv/data | xargs rm\n", "destructive", "xargs rm"
          is "ops/a4.sh" "ls /srv/data | xargs -0 rm -rf\n", "destructive", "xargs"
          is "src/a1.ts" "await prisma.order.deleteMany({ where: {} })\n", "destructive", "deleteMany"
          is "src/a2.ts" "await prisma.order.deleteMany()\n", "destructive", "deleteMany"
          is "src/a3.js" "await orders.deleteMany({}, { session })\n", "destructive", "deleteMany"
          is "src/a4.py" "orders.delete_many({})\n", "destructive", "delete_many"
          is "src/n1.ts" "await prisma.order.deleteMany({ where: { id } })\nawait orders.deleteMany({ id })\n", "", ""
          is "ops/n1.sh" "git push origin main:main\ngit push origin v1\n", "", "" ]

[<Fact>]
let ``only a folder that is really a temporary one is none of a person`` () =
    hasKinds
        [ is "ops/a1.sh" "rm -rf \"$TEMPLATE_TMP\"\n", "destructive", "$TEMPLATE_TMP"
          is "ops/a2.sh" "rm -rf data/tmp\n", "destructive", "data/tmp"
          is "ops/a9.sh" "rm -rf \"$TMPDIR_DATA\"\n", "destructive", "$TMPDIR_DATA"
          is "ops/a10.sh" "rm -rf \"${TMPDIR:-/srv/data}\"\n", "destructive", "/srv/data"
          is "ops/a3.sh" "rm -rf /tmp/../srv/data\n", "destructive", "/srv/data"
          is "ops/a4.sh" "rm -rf ./tmp/*\n", "destructive", "./tmp/*"
          is "ops/a5.sh" "find /tmp/x /srv/data -type f -delete\n", "destructive", "/srv/data"
          is "ops/a6.sh" "work=$(mktemp -d)\nwork=/srv/data\nrm -rf \"$work\"\n", "destructive", "$work"
          is "src/a7.cs" "Directory.Delete(tempDir, true);\n", "destructive", "tempDir"
          is "src/a8.js" "spawn(\"rm\", [\"-rf\", \"/srv/tmp\"])\n", "destructive", "/srv/tmp"
          is "ops/n1.sh" "rm -rf /tmp/work \"$TMPDIR/x\" \"${TMPDIR}/y\" /var/tmp/z \"${TMPDIR:-/tmp}/w\"\nfind /tmp/x -type f -delete\n", "", ""
          is "ops/n2.sh" "work=\"$(mktemp -d)\"\nrm -rf \"$work\" \"${work}/x\"\n", "", ""
          is "src/n3.cs" "Directory.Delete(Path.Combine(Path.GetTempPath(), \"x\"), true);\n", "", ""
          is "src/n4.js" "spawn(\"rm\", [\"-rf\", \"/tmp/x\"])\nfs.rmSync(path.join(os.tmpdir(), 'x'), { recursive: true })\n", "", "" ]

/// A test on time fails only for what grows with the square of the size: that takes many minutes here.
let private inTime (what: string) (f: unit -> 'a) : 'a =
    let work = Threading.Tasks.Task.Run f
    Assert.True(work.Wait(TimeSpan.FromSeconds 90.0), $"{what}: not done after 90 seconds")
    work.Result

[<Fact>]
let ``a large file is read in a time that grows with its size, and its last line counts`` () =
    let rows (between: string) =
        let sb = Text.StringBuilder "INSERT INTO t (a, b) VALUES\n"
        while sb.Length < 1_900_000 do sb.Append("('some text of a row', 'and more')," + between) |> ignore
        sb.Append("('', '');\nDROP TABLE orders;\n").ToString()
    for between in [ "\n"; " " ] do
        let found = inTime "rows" (fun () -> MarkRules.inText "db/rows.sql" (rows between))
        Assert.Equal<string list>([ "the table 'orders' and its rows" ], [ for h in found.Hits -> h.Why ])
    let alters = String.replicate 20_000 "ALTER TABLE a DROP COLUMN b " + "\nDROP TABLE orders;\n"
    Assert.NotEmpty (inTime "columns" (fun () -> MarkRules.inText "db/columns.sql" alters)).Hits
    // Ruby: many beginnings of the part that undoes, and no end
    let downs = "class A\n  def up\n    drop_table :orders\n  end\n" + String.replicate 60_000 "  def down\n      x\n"
    let found = inTime "ruby" (fun () -> MarkRules.inText "db/migrate/1_a.rb" downs)
    Assert.Contains(found.Hits, fun h -> h.Kind = "destructive")

[<Fact>]
let ``more places than are looked at are said, never passed over`` () =
    let many = String.Join("\n", [ for i in 1 .. 20_000 -> $"DROP TABLE t{i};" ])
    let m = looked [ was "db/dump.sql" (many + "\n") (many + "\nDROP TABLE orders;\n") ]
    let said = m.Files.TryFind "db/dump.sql" |> Option.map (List.map ReviewMarks.textOf >> String.concat " | ") |> Option.defaultValue ""
    Assert.True(said.Contains "'orders'" || m.Notes |> List.exists (fun n -> n.Contains "db/dump.sql"), said + String.Join("\n", m.Notes))

// ---------------------------------------------------------------------------
// Migrations
// ---------------------------------------------------------------------------

let private efUp (up: string) (down: string) =
    $"public partial class M : Migration\n{{\n    protected override void Up(MigrationBuilder migrationBuilder)\n    {{\n        {up}\n    }}\n\n    protected override void Down(MigrationBuilder migrationBuilder)\n    {{\n        {down}\n    }}\n}}\n"

[<Fact>]
let ``a migration that adds is a migration, and one that takes away is destructive as well, with its way back`` () =
    let cases =
        [ is "src/Migrations/1_Add.cs" (efUp "migrationBuilder.CreateTable(\n            name: \"orders\");" "migrationBuilder.DropTable(\n            name: \"orders\");"), "migration", "when somebody undoes it, this is lost: the table 'orders' and its rows"
          is "src/Migrations/2_Drop.cs" (efUp "migrationBuilder.DropColumn(\n            name: \"total\",\n            table: \"orders\");" "migrationBuilder.AddColumn<int>(name: \"total\", table: \"orders\");"), "destructive, migration", "DropColumn 'total', 'orders'"
          is "src/Migrations/3_Sql.cs" (efUp "migrationBuilder.Sql(\"DELETE FROM orders\");" ""), "destructive, migration", "'orders'"
          is "src/Migrations/3_Sql.Designer.cs" "class D { }\n", "", ""
          is "src/Migrations/README.md" "DROP TABLE orders\n", "", ""
          is "db/migration/V1__add.sql" "CREATE TABLE orders (id int);\n", "migration", "it changes a database"
          is "db/migration/V2__drop.sql" "DROP TABLE orders;\n", "destructive, migration", "'orders'"
          is "db/migration/U2__drop.sql" "CREATE TABLE orders (id int);\n", "migration", ""
          is "db/migration/V3__drop.sql" "DROP TABLE carts;\n", "destructive, migration", "'carts'"
          is "db/migration/U1__add.sql" "DROP TABLE orders;\n", "migration", "it undoes db/migration/V1__add.sql: when somebody runs it, this is lost: the table 'orders'"
          is "db/migrate/1_drop_total.rb" "class DropTotal < ActiveRecord::Migration[7.1]\n  def change\n    remove_column :orders, :total, :integer\n  end\nend\n", "destructive, migration", "remove_column 'orders', 'total'"
          is "db/migrate/2_add.rb" "class Add < ActiveRecord::Migration[7.1]\n  def up\n    create_table :orders\n  end\n\n  def down\n    drop_table :orders\n  end\nend\n", "migration", "when somebody undoes it"
          is "db/migrate/3_drop.rb" "class D < ActiveRecord::Migration[7.1]\n  def up\n    # drop_table :carts\n    drop_table :orders\n  end\nend\n", "destructive, migration", "the table 'orders'"
          is "alembic/versions/1_add.py" "def upgrade():\n    op.create_table('orders')\n\n\ndef downgrade():\n    op.drop_table('orders')\n", "migration", "when somebody undoes it"
          is "alembic/versions/2_drop.py" "def upgrade():\n    op.drop_column(\n        'orders',\n        'total')\n\ndef downgrade():\n    pass\n", "destructive, migration", "drop_column 'orders', 'total'"
          is "prisma/migrations/1/migration.sql" "-- DropTable\nDROP TABLE \"orders\";\n", "destructive, migration", "'orders'"
          is "prisma/migrations/2/migration.sql" "-- AlterTable\nALTER TABLE \"orders\" ADD COLUMN \"note\" TEXT;\n", "migration", ""
          is "db/migrations/1.up.sql" "CREATE TABLE a (id int);\n", "migration", ""
          is "db/migrations/1.down.sql" "DROP TABLE a;\n", "migration", "it undoes db/migrations/1.up.sql"
          is "db/migrations/2.down.sql" "DROP TABLE a;\n", "destructive, migration", "'a'"
          is "db/migrations/3.sql" "-- migrate:up\nALTER TABLE a ADD b int;\n-- migrate:down\nALTER TABLE a DROP COLUMN b;\n", "migration", "when somebody undoes it, this is lost: the column 'b'"
          is "db/migrations/7.sql" "DROP TABLE a;\n", "destructive, migration", "'a'"
          is "db/migrations/7.down.sql" "CREATE TABLE a (id int);\n", "migration", ""
          // a comment of a person starts no such part
          is "db/migrations/4.sql" "-- down with the old table\nDROP TABLE a;\n", "destructive, migration", "'a'"
          is "migrations/5.js" "exports.up = (knex) => knex.schema.createTable('a');\nexports.down = (knex) => knex.schema.dropTable('a');\n", "migration", "when somebody undoes it"
          is "migrations/6.js" "exports.up = (knex) => knex.schema.dropTable('a');\nexports.down = (knex) => knex.schema.createTable('a');\n", "destructive, migration", "the table 'a'"
          is "migrations/versions.yml" "drop: 1\n", "", "" ]
    hasKinds cases
    let m = looked [ for c, _, _ in cases -> c ]
    let back (path: string) = (mark m path "destructive").Back
    Assert.Equal("the file db/migration/U2__drop.sql is there; reins did not check that it undoes this", back "db/migration/V2__drop.sql")
    Assert.Equal("no way back found", back "db/migration/V3__drop.sql")
    Assert.Equal("a part named down is there; reins did not check that it undoes this", back "src/Migrations/2_Drop.cs")
    Assert.Equal("the file db/migrations/7.down.sql is there; reins did not check that it undoes this", back "db/migrations/7.sql")
    Assert.Equal("no way back found", back "alembic/versions/2_drop.py")
    Assert.Equal("no way back found", back "prisma/migrations/1/migration.sql")

[<Fact>]
let ``the way back is only what was found: a part that undoes nothing is none, and new settings have none in git`` () =
    let py (down: string) = $"def upgrade():\n    op.drop_table('d')\n\ndef downgrade():\n{down}\n"
    let none =
        [ "db/migrate/1_a.rb", "class A < ActiveRecord::Migration[7.0]\n  def up\n    drop_table :orders\n  end\n  def down\n    raise ActiveRecord::IrreversibleMigration\n  end\nend\n"
          "migrations/a.py", py "    raise NotImplementedError('irreversible')"
          "migrations/b.py", py "    \"\"\"Not possible.\"\"\"\n    pass"
          "migrations/c.py", py "    op.execute(\"SELECT 1\")"
          "src/Migrations/C.cs", efUp "migrationBuilder.DropTable(name: \"d\");" "throw new NotSupportedException(\n            \"irreversible\");"
          "migrations/d.ts", "export async function up(k) { await k.schema.dropTable('orders') }\nexport async function down(k) { throw new Error('irreversible') }\n"
          "migrations/e.js", "exports.up = (knex) => knex.schema.dropTable('a');\nexports.down = () => Promise.resolve();\n"
          "migrations/i.ts", "export const up = async ({ context }) => { await context.dropTable('orders') }\nexport const down = async ({ context }) => { throw new Error('no') }\n"
          "migrations/f.sql", "-- +goose Up\nDROP TABLE orders;\n-- +goose Down\nSELECT 'not possible';\n"
          "migrations/g.sql", "DROP TABLE orders;\n"
          "migrations/h.sql", "DROP TABLE carts;\n" ]
    let there =
        [ "db/migrate/2_a.rb", "class A < ActiveRecord::Migration[7.0]\n  def up\n    drop_table :orders\n  end\n  def down\n    create_table :orders\n  end\nend\n"
          "migrations/2.py", py "    op.create_table('d')"
          "migrations/2.ts", "export async function up(k) { await k.schema.dropTable('orders') }\nexport async function down(k) { await k.schema.createTable('orders') }\n"
          "migrations/2.sql", "-- +goose Up\nDROP TABLE orders;\n-- +goose Down\nCREATE TABLE orders (id int);\n" ]
    let settings = "config/appsettings.Production.json"
    let m =
        looked
            [ for path, text in none @ there do is path text
              is "migrations/g.down.sql" "-- nothing\nSELECT 1;\n"
              is "migrations/h.down.sql" "\n"
              is "config/new/appsettings.Production.json" "{ \"a\": 1 }\n"
              was settings "{ \"a\": 1 }\n" "{ \"a\": 2 }\n"
              is "db/migrate/3_a.rb" "class A < ActiveRecord::Migration[7.0]\n  def change\n    remove_column :orders, :total, :integer\n  end\nend\n" ]
    let back (path: string) = (mark m path "destructive").Back
    Assert.Equal<(string * string) list>([ for p, _ in none -> p, "no way back found" ], [ for p, _ in none -> p, back p ])
    Assert.Equal<(string * string) list>([ for p, _ in there -> p, "a part named down is there; reins did not check that it undoes this" ], [ for p, _ in there -> p, back p ])
    Assert.Equal("not known", back "config/new/appsettings.Production.json")
    Assert.Equal("the settings from before are in git", back settings)
    // Rails can turn `change` around by itself, or not
    Assert.Equal("not known", back "db/migrate/3_a.rb")

// ---------------------------------------------------------------------------
// Folders, git, rights, names
// ---------------------------------------------------------------------------

[<Fact>]
let ``a recursive deletion by its known command or call is destructive, unless it names a temporary folder`` () =
    hasKinds
        [ is "ops/a1.sh" "rm -rf \"$DATA_DIR\"\n", "destructive", "all that is in the folder $DATA_DIR"
          is "ops/a2.sh" "rm -f \\\n  --recursive \\\n  /srv/data\n", "destructive", "/srv/data"
          is "ops/a3.sh" "rm /srv/data -R # tmp\n", "destructive", "/srv/data"
          // a comment does not go on in the next line
          is "ops/a4.sh" "# tidy \\\nrm -rf /srv/data\n", "destructive", "/srv/data"
          is "ops/a5.sh" "rm -rf templates\n", "destructive", "templates"
          is "ops/a6.sh" "rm -rf /tmp/work /srv/data\n", "destructive", "/srv/data"
          is "ops/a7.sh" "find /srv/data -type f -delete\n", "destructive", "/srv/data"
          is "ops/a8.ps1" "Remove-Item `\n  C:\\data -Recurse -Force\n", "destructive", "C:\\data"
          is "ops/a9.cmd" "rmdir /s /q C:\\data\n", "destructive", "C:\\data"
          is "src/b1.cs" "Directory.Delete(\n    dataDir,\n    recursive: true);\n", "destructive", "dataDir"
          is "src/b2.py" "shutil.rmtree(data_dir)\n", "destructive", "data_dir"
          is "src/b3.ts" "await fs.rm(dataDir, {\n  recursive: true,\n})\n", "destructive", "dataDir"
          is "src/b4.go" "err := os.RemoveAll(dataDir)\n", "destructive", "dataDir"
          is "src/b5.fs" "run \"rm\" [ \"-rf\"; dataDir ]\n", "destructive", "dataDir"
          is "src/b6.js" "spawn(\"rm\", [\"-rf\", dataDir])\n", "destructive", "dataDir"
          is "package.json" "{ \"scripts\": { \"clean\": \"rm -rf data\", \"t\": \"x\" } }\n", "destructive, structure", "all that is in the folder data"
          is "ops/n1.sh" "rm -rf \"$TMPDIR/work\"\nwork=$(mktemp -d)\nrm notes.txt\nrm -f a b\ngit rm -r old\ndocker run --rm -it x\n", "", ""
          is "src/n2.cs" "Directory.Delete(dataDir);\nlist.RemoveAll(x => x.IsOld);\n", "", ""
          is "tests/n3.cs" "Directory.Delete(dataDir, true);\n", "", ""
          is "src/CartTests.cs" "Directory.Delete(dataDir, true);\n", "", ""
          is "docs/n4.md" "Run rm -rf /srv/data\n", "", ""
          is "Dockerfile" "RUN apt-get update && rm -rf /var/lib/apt/lists/*\n", "", ""
          is "src/latest/Prices.cs" "Directory.Delete(dataDir, true);\n", "destructive", "dataDir" ]

[<Fact>]
let ``git history, rights, keys, builds, production settings and dependencies have their marks`` () =
    hasKinds
        [ is "ops/a1.sh" "git push origin main --force-with-lease\n", "destructive", "commits on the server"
          is "ops/a2.sh" "git push origin +main\n", "destructive", "commits on the server"
          is "ops/a3.sh" "git -C repo reset HEAD~1 --hard\n", "destructive", "commits or files that git then has no name for"
          is "src/a4.fs" "git dir [ \"update-ref\"; \"-d\"; name ]\n", "destructive", "update-ref"
          is "src/a5.js" "git(['push',\n 'origin', '--force'])\n", "destructive", "push"
          is "ops/n1.sh" "git push origin main\ngit reset HEAD a.txt\ngit branch -d done\n", "", ""
          is "ops/b1.sh" "chmod 777 run.sh\n", "access", "it changes rights: chmod 7"
          is "src/b2.fs" "File.SetUnixFileMode(path, mode)\n", "access", "it changes rights"
          is "src/auth/Login.cs" "class Login { }\n", "access", "its name says auth"
          is "src/UserPERMISSIONS.cs" "class P { }\n", "access", "its name says permissions"
          is "src/Author.cs" "class Author { }\n", "", ""
          is "src/tokens.cs" "class Tokens { }\n", "", ""
          is "docs/auth.md" "text\n", "", ""
          is "certs/server.PEM" "x\n", "access", "its name is that of a file with a key or a secret"
          is ".env.local" "A=1\n", "access", "a key or a secret"
          is ".github/workflows/release.yml" "on: push\n", "access", "the server that builds and releases runs it"
          is "pipeline.manifest.json" "{}\n", "access", "the protected area pipeline.manifest.json"
          is "config/appsettings.Production.json" "{ \"a\": 1 }\n", "destructive", "how production runs until now"
          is "config/product.json" "{ \"a\": 1 }\n", "", ""
          is "src/New/New.csproj" "<Project><ItemGroup><PackageReference Include=\"Dapper\"\n Version=\"2.1\" /></ItemGroup></Project>\n", "structure", "a new project; a new dependency or version: Dapper 2.1"
          was "src/Old.csproj" "<Project><ItemGroup><PackageReference Include=\"Dapper\" Version=\"2.1\" /></ItemGroup></Project>\n" "<Project><ItemGroup><PackageReference Include=\"Dapper\" Version=\"2.2\" /></ItemGroup></Project>\n", "structure", "Dapper 2.1 to 2.2"
          was "src/Same.csproj" "<Project><ItemGroup><PackageReference Include=\"Dapper\" Version=\"2.1\" /></ItemGroup></Project>\n" "<Project>\n<ItemGroup><PackageReference Version=\"2.1\" Include=\"Dapper\" /></ItemGroup></Project>\n", "", ""
          was "web/package.json" "{ \"dependencies\": { \"a\": \"1\" } }\n" "{ \"version\": \"2\", \"dependencies\": { \"a\": \"1\", \"b\": \"2\" } }\n", "structure", "b 2"
          was "py/requirements.txt" "flask==2.0\n" "flask==2.0\nredis>=5\n", "structure", "redis >=5"
          was "go.mod" "module x\nrequire (\n\tgithub.com/a/b v1.0.0\n)\n" "module x\nrequire (\n\tgithub.com/a/b v1.1.0\n)\n", "structure", "github.com/a/b v1.0.0 to v1.1.0"
          was "rs/Cargo.toml" "[dependencies]\nserde = \"1\"\n" "[dependencies]\nserde = \"1\"\ntokio = { version = \"1\" }\n", "structure", "tokio"
          was "py/pyproject.toml" "[project]\nname = \"x\"\ndependencies = [\n  \"flask\",\n]\n" "[project]\nname = \"x\"\ndependencies = [\n  \"flask\",\n  \"redis>=5\",\n]\n", "structure", "redis >=5" ]

// ---------------------------------------------------------------------------
// By form alone nothing is hidden
// ---------------------------------------------------------------------------

[<Fact>]
let ``a statement counts when the change touches it, moves it, uncovers it, or hides it in signs nobody sees`` () =
    let filler = String.replicate 40 "SELECT 1;\n"
    hasKinds
        [ // it was there and is not touched
          was "db/a1.sql" $"DROP TABLE orders;\n{filler}" $"DROP TABLE orders;\n{filler}SELECT 2;\n", "", ""
          // the WHERE goes, far from the line that deletes
          was "db/a2.sql" $"DELETE FROM orders\n  USING a,\n  b,\n  c,\n  d,\n  e\n  WHERE id = 1;\n" "DELETE FROM orders\n  USING a,\n  b,\n  c,\n  d,\n  e;\n", "destructive", "'orders'"
          // the comment around it goes
          was "db/a3.sql" $"/*\n{filler}DROP TABLE orders;\n{filler}*/\n" $"{filler}DROP TABLE orders;\n{filler}", "destructive", "'orders'"
          // moved inside the file, and from one file into another
          was "db/a4.sql" $"DROP TABLE orders;\n{filler}" $"{filler}DROP TABLE orders;\n", "destructive", "'orders'"
          was "db/a5.sql" "DROP TABLE orders;\nSELECT 1;\n" "SELECT 1;\n", "", ""
          is "db/a6.sql" "DROP TABLE orders;\n", "destructive", "'orders'"
          is "db/a7.sql" "DR\u200bOP\u00a0TA\u00adBLE \u202eorders;\n", "destructive", "the table 'orders'"
          is "db/a8.sql" ("SELECT '" + String('x', 900_000) + "'; dRoP tAbLe orders;\n"), "destructive", "'orders'"
          is "src/a9.js" (String.replicate 30_000 "a(\"b\");" + "db.query(\"DROP TABLE orders\");" + String.replicate 30_000 "a(\"b\");"), "destructive", "'orders'"
          is "src/b1.cs" "\ufeff// x\u2028Directory.Delete(dataDir, true);\n", "destructive", "dataDir"
          was "old/auth.cs" "class A { }\n" "", "access", "its name says auth; the file is removed, git still has it"
          was "old/drop.sql" "DROP TABLE orders;\n" "", "", ""
          is "new/AUTH.cs" "class A { }\n", "access", "its name says auth" ]

[<Fact>]
let ``a file that is no text or too large is looked at by its name only, and the list says so`` () =
    changed "" "" [ is "src/a.cs" "class A { }\n" ] (fun ws _ ->
        let start = git ws [ "rev-parse"; "HEAD" ]
        File.WriteAllBytes(at ws "src/tool.exe", [| 0uy; 1uy; 2uy |])
        File.WriteAllText(at ws "db.sql", "DROP TABLE orders;\n" + String('-', 2_100_000))
        File.WriteAllText(at ws "wide.sql", "DROP TABLE orders;\n", Text.Encoding.Unicode)
        commitAll ws "more"
        openAt ws start |> ignore
        let m = marksNow ws
        Assert.Contains(m.Notes, fun n -> n.StartsWith "looked at by their name only" && n.Contains "src/tool.exe" && n.Contains "db.sql" && not (n.Contains "wide.sql"))
        // a database tool writes SQL with two bytes a letter, and git takes it for no text
        Assert.Equal<string list>([ "destructive" ], kindsIn m "wide.sql"))

// ---------------------------------------------------------------------------
// The rules of the human
// ---------------------------------------------------------------------------

let private rules (list: string) = """{"project":{"name":"Shop"},"review":{"marks":[""" + list + "]}}"

[<Fact>]
let ``the rules of the human mark files and lines, take a mark of reins away, and never a destructive one`` () =
    let manifest =
        rules """{"files":"src/Billing/**","kind":"money","why":"invoices"},
                 {"files":"src/**","text":"deleteTree","kind":"destructive","why":"deletes folders for good"},
                 {"files":"specs/**","kind":"access","off":true,"why":"documents"},
                 {"files":"**","kind":"destructive","off":true,"why":"no"},
                 {"files":"src/**","kind":"beauty","why":"x"},
                 {"files":"src/a.cs","kind":"structure"},
                 {"files":"src/late.cs","kind":"structure","why":"the core","from":{"map":"abc"}}"""
    changed manifest ""
        [ is "src/Billing/Invoice.cs" "class I { }\n"; was "src/a.cs" "a\n" "a\nPathSafety.Delete\u200bTree root\n// deletetree\n"; was "src/b.cs" "deleteTree root\n" "deleteTree root\nb\n"
          is "specs/auth.sh" "chmod 1 a\n"; is "specs/x.sql" "DROP TABLE a;\n"; is "src/late.cs" "x\n" ]
        (fun ws start ->
            let out = openAt ws start
            let m = marksNow ws
            Assert.Equal<string list>([ "money: invoices (your rule 1)" ], m.Files["src/Billing/Invoice.cs"] |> List.map ReviewMarks.textOf)
            Assert.Equal<string list>([ "destructive: deletes folders for good (line 2, 2 places, your rule 2)" ], m.Files["src/a.cs"] |> List.map ReviewMarks.textOf)
            Assert.Equal<string list>([], kindsIn m "src/b.cs")
            Assert.Equal<string list>([], kindsIn m "specs/auth.sh")
            Assert.Equal<string list>([ "destructive" ], kindsIn m "specs/x.sql")
            Assert.Equal<string list>([ "structure" ], kindsIn m "src/late.cs")
            Assert.Contains("your rule 3 (specs/**: documents) took away 1 mark(s) of the kind access: specs/auth.sh", m.Notes)
            for part in [ "rule 4 in review.marks is not used: a destructive mark is not taken away"; "rule 5 in review.marks is not used: its kind 'beauty'"; "rule 6 in review.marks is not used: it gives no reason" ] do
                Assert.Contains(m.Notes, fun n -> n.Contains part)
                Assert.Contains(part, out))

[<Fact>]
let ``the rules count as they were when the work started, and a change of them is a mark of its own`` () =
    let before, after = rules """{"files":"src/**","kind":"money","why":"a"}""", rules """{"files":"docs/**","kind":"money","why":"b"},{"files":"pipeline.manifest.json","kind":"access","off":true,"why":"c"}"""
    changed before after [ is "src/a.cs" "a\n"; is "docs/b.md" "b\n" ] (fun ws start ->
        openAt ws start |> ignore
        let m = marksNow ws
        Assert.Equal<string list>([ "money" ], kindsIn m "src/a.cs")
        Assert.Equal<string list>([], kindsIn m "docs/b.md")
        Assert.Contains("it changes your rules for these marks", ReviewMarks.textOf (List.last m.Files["pipeline.manifest.json"])))
    // rules that come with the change count for nothing in it
    changed "" after [ is "docs/b.md" "b\n" ] (fun ws start ->
        openAt ws start |> ignore
        let m = marksNow ws
        Assert.Equal<string list>([], kindsIn m "docs/b.md")
        Assert.Equal<string list>([ "access" ], kindsIn m "pipeline.manifest.json"))
    // another change of the manifest is only the protected area
    changed before (before.Replace("Shop", "Store")) [ is "docs/b.md" "b\n" ] (fun ws start ->
        openAt ws start |> ignore
        Assert.DoesNotContain("your rules", ReviewMarks.textOf (List.exactlyOne (marksNow ws).Files["pipeline.manifest.json"])))

[<Fact>]
let ``the rules stay those of the first round, also in a round that starts after it`` () =
    let before = rules """{"files":"src/**","kind":"money","why":"a"}"""
    let loose = rules """{"files":"docs/**","kind":"money","why":"b"}"""
    let next (ws: string) (file: string) =
        write (at ws file) "next\n"
        commitAll ws "next"
        ok ws [ "open"; session ] |> ignore
        marksNow ws
    // a verdict for the whole round: the next package starts where this one ended
    for was in [ before; "" ] do
        changed was loose [ is "src/a.cs" "a\n" ] (fun ws start ->
            openAt ws start |> ignore
            ok ws [ "verdict"; session; "changes_requested" ] |> ignore
            for file in [ "src/b.cs"; "src/c.cs" ] do
                let m = next ws file
                Assert.Equal<string list>((if was = "" then [] else [ "money" ]), kindsIn m file)
                Assert.False(m.Files.ContainsKey "pipeline.manifest.json")
                // no package shows that change any more, and nobody approved it
                Assert.Contains(m.Notes, fun n -> n.Contains "your rules in review.marks were changed" && n.Contains "is not in this package")
                ok ws [ "verdict"; session; "changes_requested" ] |> ignore
            write (at ws "docs/x.md") "x\n"
            Assert.Equal<string list>([], kindsIn (next ws "docs/b.md") "docs/b.md"))
    // by file: the manifest stays in the package, and marked, until it has an ok of its own
    changed before loose [ is "src/a.cs" "a\n" ] (fun ws start ->
        openAt ws start |> ignore
        ok ws (answer ws "review\nchange src/a.cs no\nrest unread") |> ignore
        let m = next ws "src/b.cs"
        Assert.Equal<string list>([ "money" ], kindsIn m "src/b.cs")
        Assert.Equal<string list>([ "access" ], kindsIn m "pipeline.manifest.json")
        Assert.Contains("it changes your rules", ReviewMarks.textOf (List.last m.Files["pipeline.manifest.json"])))

[<Fact>]
let ``a manifest that git does not have counts as it is on disk, and the list says so`` () =
    changed "" "" [ is "src/a.cs" "a\n" ] (fun ws start ->
        write (at ws ".git/info/exclude") "pipeline.manifest.json\n"
        write (Repos.manifestPath ws) (rules """{"files":"src/**","kind":"money","why":"a"}""")
        openAt ws start |> ignore
        let m = marksNow ws
        Assert.Equal<string list>([ "money" ], kindsIn m "src/a.cs")
        Assert.Contains("your rules in review.marks count as they are on disk: pipeline.manifest.json is not in git", m.Notes))

[<Fact>]
let ``review open names the rules when they mark more than a third of the files`` () =
    let files n = [ for i in 1 .. 6 -> is (if i <= n then $"src/{i}.txt" else $"docs/{i}.txt") "x\n" ]
    let manifest = rules """{"files":"src/**","kind":"money","why":"a"}"""
    changed manifest "" (files 3) (fun ws start -> Assert.Contains("mark 3 of 6 files, more than a third. When so much is marked, a mark says little: rule 1 (src/**: a): 3", openAt ws start))
    changed manifest "" (files 2) (fun ws start -> Assert.DoesNotContain("more than a third", openAt ws start))

// ---------------------------------------------------------------------------
// The answer
// ---------------------------------------------------------------------------

/// Five files, numbered by their names: 1 db/drop.sql is destructive, 3 src/auth.cs and 5 src/pay.cs are marked, 2 and 4 are not.
let private five = rules """{"files":"src/pay.cs","kind":"money","why":"invoices"}"""

let private round (f: string -> string -> unit) =
    changed five "" [ is "db/drop.sql" "DROP TABLE orders;\n"; is "src/a.txt" "a\n"; is "src/auth.cs" "class A { }\n"; is "src/b.txt" "b\n"; was "src/pay.cs" "class P { }\n" "class Q { }\n" ] (fun ws start ->
        openAt ws start |> ignore
        f ws start)

let private nothingStored (ws: string) =
    Assert.True((ReviewStore.readVerdict ws session (List.max (ReviewStore.rounds ws session))).IsNone)

[<Fact>]
let ``the list shows the marked files first, a destructive one before the others, with what is lost`` () =
    round (fun ws _ ->
        let shown = (ok ws [ "parts"; session ]).ReplaceLineEndings "\n"
        let at (text: string) = match shown.IndexOf(text, StringComparison.Ordinal) with -1 -> failwith $"'{text}' is not in:\n{shown}" | i -> i
        let order =
            [ "not marked: no rule found anything; that does not say it is safe"
              "marked: each wants an ok of its own, rest ok does not cover them"
              "    1  db/drop.sql  [open]"
              "       what is lost: the table 'orders' and its rows\n       the way back: no way back found\n       a copy: not known\n       destructive: the table 'orders' and its rows (line 1)"
              "    3  src/auth.cs  [open]\n       access: its name says auth"
              "    5  src/pay.cs  [open]\n       money: invoices (your rule 1)"
              "    2  src/a.txt  [open]" ]
        Assert.Equal<int list>(List.sort (List.map at order), List.map at order)
        // no line to copy before the human read them
        Assert.DoesNotContain("ok 3 5", shown)
        // the same for the page
        let o = JsonNode.Parse(ok ws [ "parts"; session; "--json" ]).AsObject()
        Assert.Equal<int list>([ 1; 3; 5; 2; 4 ], [ for p in o["parts"].AsArray() -> p["number"].GetValue<int>() ])
        Assert.Equal<string list>([ "what is lost"; "the way back"; "a copy" ], [ for l in o["parts"].[0].["loss"].AsArray() -> string l["name"] ])
        Assert.True(o["marks"].["looked"].GetValue<bool>()))

[<Fact>]
let ``no example to copy approves a destructive file`` () =
    round (fun ws _ ->
        let shown () = (ok ws [ "parts"; session ]).Split '\n' |> Array.map (fun l -> l.TrimEnd '\r')
        let gate () = ReviewRequest.gateText ws session "" false
        Assert.Contains("  ok 2", shown ())
        Assert.DoesNotContain("  ok 1", shown ())
        Assert.DoesNotContain("ok 1", gate ())
        ok ws (answer ws "review\nok 3 5\nrest unread") |> ignore
        Assert.Contains("  ok 2", shown ())
        Assert.Contains("for example ok 2)", gate ())
        ok ws (answer ws "review\nok 2 4\nunread 1") |> ignore
        Assert.Contains("  ok N", shown ())
        Assert.Contains("for example ok N)", gate ()))

[<Fact>]
let ``rest ok covers no marked file: the refusal names each, gives the line to add, and the destructive one apart`` () =
    round (fun ws _ ->
        let why = refused ws (answer ws "review\nrest ok")
        for text in
            [ "rest ok does not cover a marked file: 1 db/drop.sql (destructive: the table 'orders' and its rows (line 1))"
              "rest ok does not cover a marked file: 3 src/auth.cs (access: its name says auth)"
              "add this line: ok 3 5"
              "1 db/drop.sql is destructive and in no line to copy. what is lost: the table 'orders' and its rows; the way back: no way back found; a copy: not known. When that is right, write ok and its number yourself" ] do
            Assert.Contains(text, why)
        nothingStored ws
        // told together with every other fault, and not when a line with ok could not be read
        let both = refused ws (answer ws "review\nchange 9 x\nrest ok")
        Assert.Contains("add this line: ok 3 5", both)
        Assert.Contains("9", both)
        Assert.DoesNotContain("add this line", refused ws (answer ws "review\nok 1 3 55\nrest ok"))
        // no answer at all names the reason too
        Assert.Contains("3 src/auth.cs has no answer (access: its name says auth)", refused ws (answer ws "review\nok 1 2 4 5"))
        // a file with a change needs no ok
        Assert.Contains("verdict changes_requested", ok ws (answer ws "review\nok 1 3\nchange 5 no\nrest ok"))
        let a = (ReviewStore.readAnswer ws session 1).Value
        Assert.Equal<(string list * bool) list>([ [ "destructive" ], false; [], true; [ "access" ], false; [], true; [ "money" ], false ], [ for p in a.Parts -> p.Marks, p.Rest ]))

[<Fact>]
let ``the own ok of each marked file approves the round, and what is stored says so`` () =
    round (fun ws _ ->
        let out = ok ws (answer ws "review\nok 1 3 5\nrest ok")
        Assert.Contains("5 approved, 0 changes; 3 marked files, each by its own ok; rest ok covers 2 files", out)
        let a = (ReviewStore.readAnswer ws session 1).Value
        Assert.Equal<string list>([], List.filter (fun (l: string) -> l.Contains "marked") (ReviewAnswer.lines 1 "approved" [ for p in a.Parts do if p.Marks.IsEmpty then p ] []))
        let lines = ReviewAnswer.lines 1 "approved" a.Parts a.Comments
        Assert.Contains("approved 1 (marked: destructive) db/drop.sql", lines)
        Assert.Contains("approved 2 (rest ok) src/a.txt", lines))

[<Fact>]
let ``the message in the chat is refused with the line to add even among many faults, and keeps its text`` () =
    round (fun ws _ ->
        let chats = Path.Combine(string (Path.GetDirectoryName ws), "chats")
        UsageLogs.withRoots { Claude = chats; Copilot = Path.Combine(chats, "none") } <| fun () ->
        Assert.Equal(Ok(), RunGuard.writeChatBinding ws session "c1" now)
        ok ws [ "parts"; session ] |> ignore
        let say (text: string) = String.Join("\n", ReviewParts.promptReviewFrom (ChatRows.sent "c1" text ChatRows.typed) ws [ session ] text (Some "c1") now)
        let many = String.Join("\n", [ for i in 100 .. 140 -> $"change {i} x" ])
        let why = say $"review\n{many}\nrest ok"
        Assert.Contains("ok 3 5", why)
        Assert.Contains("1 db/drop.sql is destructive", why)
        Assert.Contains("your message stays as you wrote it", why)
        Assert.Contains("recorded your answer", say "review\nok 1\nok 3 5\nrest ok")
        Assert.Contains("verdict approved", ok ws [ "answer"; session ]))

[<Fact>]
let ``a verdict for the whole round approves no marked file, in the terminal and from arv, and nothing is stored`` () =
    round (fun ws _ ->
        let why = refused ws [ "verdict"; session; "approved" ]
        for text in [ "3 marked files want an ok of their own"; "add this line: ok 3 5"; "1 db/drop.sql is destructive"; "reins review answer s1 --round 1" ] do Assert.Contains(text, why)
        nothingStored ws
        let arv: ReviewArv.Arv = { Installed = true; Run = fun argv _ -> Some 0, (if List.contains "gate" argv then """{"gate":"open","review":"a","round":1,"reason":null,"next":"n"}""" else "{}") }
        let out, err = new StringWriter(), new StringWriter()
        Assert.Equal(1, ReviewCli.runFull (Some arv) None out err now ws [ "verdict"; session; "--arv" ])
        Assert.Contains("ok 3 5", err.ToString())
        nothingStored ws
        Assert.Contains("verdict changes_requested", ok ws [ "verdict"; session; "changes_requested" ]))
    // without a mark all is as before
    changed "" "" [ is "src/a.txt" "a\n" ] (fun ws start ->
        openAt ws start |> ignore
        Assert.Contains("verdict approved", ok ws [ "verdict"; session; "approved" ]))

[<Fact>]
let ``an approval is kept for a marked file only when it was an ok of its own`` () =
    round (fun ws start ->
        ok ws (answer ws "review\nok 1 3 5\nchange 4 no\nrest ok") |> ignore
        // src/a.txt went with rest ok; a finding of the next round marks it
        write (at ws "src/b.txt") "bb\n"
        commitAll ws "fix"
        openAt ws start |> ignore
        let state () = match ReviewStore.latestRound ws session |> Result.bind (ReviewParts.listOf ws session) with Ok ps -> [ for p in ps -> p.State ] | Error e -> failwith e
        Assert.Equal<string list>([ "approved"; "approved"; "approved"; "open"; "approved" ], state ())
        ok ws [ "findings"; "add"; session; "--at"; "src/a.txt:1"; "--severity"; "major"; "--claim"; "it is wrong"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        Assert.Equal<string list>([ "approved"; "open"; "approved"; "open"; "approved" ], state ())
        let shown = ok ws [ "parts"; session ]
        Assert.Contains("approved in round 1 by rest ok; it is marked now, so it needs an ok of its own", shown)
        Assert.Contains("finding: F001: major, it is wrong (line 1)", shown)
        Assert.Contains("add this line: ok 2", refused ws (answer ws "review\nrest ok"))
        // the human rejected it, so it marks nothing
        ok ws [ "triage"; session; "F001"; "reject"; "--reason"; "no" ] |> ignore
        Assert.Contains("verdict approved", ok ws (answer ws "review\nrest ok")))

[<Fact>]
let ``a mark that comes after the list was shown opens the answer to that list again`` () =
    round (fun ws _ ->
        Assert.Equal(Ok(), RunGuard.writeChatBinding ws session "c1" now)
        ok ws [ "parts"; session ] |> ignore
        Assert.Contains("recorded your answer", String.Join("\n", ReviewParts.promptReview ws [ session ] "review\nok 1 3 5\nrest ok" (Some "c1") now))
        ok ws [ "findings"; "add"; session; "--at"; "src/a.txt:1"; "--severity"; "blocker"; "--claim"; "c"; "--evidence"; "e"; "--suggest"; "s" ] |> ignore
        Assert.Contains("a mark changed since", refused ws [ "answer"; session ])
        nothingStored ws)

[<Fact>]
let ``marks that somebody changed are not taken: nothing is approved until the review is opened again`` () =
    round (fun ws start ->
        let file = ReviewMarks.marksPath ws session 1
        let good = File.ReadAllText file
        for bad in [ Some(good.Replace("destructive", "money")); None ] do
            (match bad with Some text -> File.WriteAllText(file, text) | None -> File.Delete file)
            Assert.Contains("the marks of round 1 are not the ones its package names", refused ws [ "parts"; session ])
            Assert.Contains("are not the ones", refused ws [ "verdict"; session; "approved" ])
            nothingStored ws
        // nor when the line that names them is taken out of the package as well
        File.Delete file
        let package = ReviewStore.packagePath ws session 1
        File.WriteAllLines(package, File.ReadAllLines package |> Array.filter (fun l -> not (l.Contains "marks.json")))
        Assert.Contains("the marks of round 1 are not the ones its package names", refused ws [ "parts"; session ])
        Assert.Contains("are not the ones", refused ws [ "verdict"; session; "approved" ])
        nothingStored ws
        Assert.Contains("verdict changes_requested", ok ws [ "verdict"; session; "changes_requested" ])
        openAt ws start |> ignore
        Assert.Contains("destructive", ok ws [ "parts"; session ]))

[<Fact>]
let ``the card of the gate names the marks, and the package tells the reviewer nothing of what an agent marked`` () =
    changed "" "" [ is "src/a.txt" "a\n"; is "src/auth.cs" "class A { }\n" ] (fun ws start ->
        HubDataTests.step ws session "implement-1" now None
        write (Runs.handoffPath (Runs.sessionDir ws session) "implement-1") """{"result":"done","outputs":{"marks":[{"file":"src/a.txt","kind":"business logic","why":"the rule for discounts"},{"file":"src/a.txt","kind":"finding","why":"x"}]}}"""
        openAt ws start |> ignore
        Assert.Equal<string list>([ "business logic" ], kindsIn (marksNow ws) "src/a.txt")
        let r = match ReviewStore.latestRound ws session with Ok r -> r | Error e -> failwith e
        let card = match ReviewRequest.summary ws session "short" r with Ok s -> s | Error e -> failwith e
        Assert.Contains("[agent] marked src/a.txt: business logic: says the agent of card implement-1: the rule for discounts", card)
        Assert.Contains("[tool] marked src/auth.cs: access: its name says auth", card)
        Assert.DoesNotContain("discounts", File.ReadAllText(ReviewStore.packagePath ws session 1)))

[<Fact>]
let ``the handoff takes five marks at most, of known kinds and for files of the change`` () =
    let card: HandoffRules.CardInfo = { TaskId = None; RequiredOutputs = []; DeclaredFiles = []; Modules = []; KnownModules = None; DeliversCode = true }
    let reasons (marks: string) =
        (HandoffRules.check ("{\"result\":\"done\",\"summary\":\"s\",\"artifacts\":[],\"outputs\":{\"marks\":" + marks + "}}") card (fun _ -> true) 1000 [ "src/a.cs" ]).Reasons
        |> List.filter (fun r -> r.Contains "marks")
    let one (file: string) (kind: string) = "{\"file\":\"" + file + "\",\"kind\":\"" + kind + "\",\"why\":\"w\"}"
    Assert.Empty(reasons $"""[{one "src/a.cs" "money"},{one "./src/a.cs" "destructive"}]""")
    let many = String.Join(",", List.replicate 6 (one "src/a.cs" "money"))
    Assert.Contains("marks has 6 entries; 5 are the limit", List.exactlyOne (reasons $"[{many}]"))
    Assert.Contains("is no file this card changed", List.exactlyOne (reasons $"""[{one "src/b.cs" "money"}]"""))
    Assert.Contains("marks[0].kind is 'finding'", List.exactlyOne (reasons $"""[{one "src/a.cs" "finding"}]"""))
    Assert.Contains("needs file, kind and why", List.exactlyOne (reasons """[{"file":"src/a.cs"}]"""))
    Assert.Contains("marks is not an array", List.exactlyOne (reasons "3"))
