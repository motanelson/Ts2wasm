// TS2Wasm - TypeScript-like source to WebAssembly binary compiler.
// Usage: Ts2Wasm.exe file.ts file.wasm
// Supported subset: functions, i32/f64/bool/void, let/const, return,
// arithmetic, comparisons, function calls, if/else, while, and for loops.
// This is a standalone compiler; it does not require the TypeScript (tsc) compiler.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

internal static class Program
{
    static int Main(string[] args)
    {
        Console.BackgroundColor=ConsoleColor.White;
        Console.ForegroundColor = ConsoleColor.Black;
        Console.Clear();
        if (args.Length != 2)
        {
            
            Console.WriteLine("Usage: Ts2Wasm.exe file.ts file.wasm");
            return 1;
        }

        try
        {
            string source = File.ReadAllText(args[0], Encoding.UTF8);
            byte[] wasm = new Compiler(source).Compile();
            File.WriteAllBytes(args[1], wasm);
            Console.WriteLine("Compilation successful.");
            Console.WriteLine("Input : " + args[0]);
            Console.WriteLine("Output: " + args[1]);
            Console.WriteLine("Size  : " + wasm.Length + " bytes");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("Compilation error: " + ex.Message);
            return 2;
        }
    }
}

internal sealed class Token
{
    public string Text = "";
    public string Kind = "";
    public int Line;
}

internal sealed class Lexer
{
    readonly string s;
    int p, line = 1;
    readonly List<Token> tokens = new List<Token>();
    static readonly string[] Two = { "==", "!=", "<=", ">=", "&&", "||", "+=", "-=", "*=", "/=", "++", "--" };

    public Lexer(string source) { s = source; }

    public List<Token> Run()
    {
        while (p < s.Length)
        {
            char c = s[p];
            if (char.IsWhiteSpace(c)) { if (c == '\n') line++; p++; continue; }
            if (c == '/' && Peek(1) == '/') { while (p < s.Length && s[p] != '\n') p++; continue; }
            if (c == '/' && Peek(1) == '*')
            {
                p += 2;
                while (p < s.Length && !(s[p] == '*' && Peek(1) == '/')) { if (s[p++] == '\n') line++; }
                if (p < s.Length) p += 2;
                continue;
            }
            int ln = line;
            if (char.IsLetter(c) || c == '_')
            {
                int a = p++;
                while (p < s.Length && (char.IsLetterOrDigit(s[p]) || s[p] == '_')) p++;
                Add(s.Substring(a, p - a), "id", ln); continue;
            }
            if (char.IsDigit(c))
            {
                int a = p++;
                while (p < s.Length && (char.IsDigit(s[p]) || s[p] == '.')) p++;
                Add(s.Substring(a, p - a), "num", ln); continue;
            }
            if (c == '"' || c == '\'')
            {
                char q = c; p++; StringBuilder b = new StringBuilder();
                while (p < s.Length && s[p] != q)
                {
                    if (s[p] == '\\' && p + 1 < s.Length)
                    {
                        p++; char e = s[p++];
                        b.Append(e == 'n' ? '\n' : e == 't' ? '\t' : e);
                    }
                    else b.Append(s[p++]);
                }
                if (p >= s.Length) throw new Exception("Line " + ln + ": unterminated string");
                p++; Add(b.ToString(), "str", ln); continue;
            }
            string op = Two.FirstOrDefault(x => s.Substring(p).StartsWith(x, StringComparison.Ordinal));
            if (op != null) { p += op.Length; Add(op, "op", ln); continue; }
            if ("{}()[];,:.+-*/%<>=!&|^".IndexOf(c) >= 0) { p++; Add(c.ToString(), "op", ln); continue; }
            throw new Exception("Line " + ln + ": invalid character '" + c + "'");
        }
        Add("<eof>", "eof", line);
        return tokens;
    }

    char Peek(int n) { return p + n < s.Length ? s[p + n] : '\0'; }
    void Add(string t, string k, int l) { tokens.Add(new Token { Text = t, Kind = k, Line = l }); }
}

internal sealed class Compiler
{
    readonly List<Token> t;
    int p;
    readonly List<Fn> funcs = new List<Fn>();
    readonly Dictionary<string, int> fnIndex = new Dictionary<string, int>();
    readonly List<byte[]> bodies = new List<byte[]>();
    readonly List<byte> types = new List<byte>();
    readonly List<uint> typeIndices = new List<uint>();
    readonly List<string> typeKeys = new List<string>();

    const byte I32 = 0x7f, F64 = 0x7c, VOID = 0x40;

    sealed class Fn
    {
        public string Name = "", Ret = "void";
        public bool Exported;
        public List<(string name, string type)> Params = new List<(string, string)>();
        public Stmt Body = new Block();
        public uint TypeIndex;
        public List<byte> Code = new List<byte>();
        public List<string> LocalTypes = new List<string>();
        public Dictionary<string, int> Vars = new Dictionary<string, int>();
        public int ParamCount;
    }
    abstract class Expr { public int Line; }
    sealed class Num : Expr { public string V = ""; }
    sealed class Var : Expr { public string Name = ""; }
    sealed class Unary : Expr { public string Op = ""; public Expr E = null!; }
    sealed class Binary : Expr { public string Op = ""; public Expr A = null!, B = null!; }
    sealed class Call : Expr { public string Name = ""; public List<Expr> Args = new List<Expr>(); }
    abstract class Stmt { }
    sealed class Block : Stmt { public List<Stmt> Items = new List<Stmt>(); }
    sealed class Decl : Stmt { public string Name = "", Type = "i32"; public Expr? Value; }
    sealed class ExprStmt : Stmt { public Expr E = null!; }
    sealed class Ret : Stmt { public Expr? E; }
    sealed class If : Stmt { public Expr Cond = null!; public Stmt Yes = null!, No = null!; }
    sealed class While : Stmt { public Expr Cond = null!; public Stmt Body = null!; }
    sealed class For : Stmt { public Stmt? Init; public Expr? Cond, Step; public Stmt Body = null!; }

    public Compiler(string source) { t = new Lexer(source).Run(); }

    public byte[] Compile()
    {
        while (!Is("<eof>"))
        {
            bool exported = Match("export");
            Need("function");
            Fn f = new Fn { Name = NeedId().Text, Exported = exported };
            Need("(");
            if (!Is(")"))
            {
                do
                {
                    string n = NeedId().Text; Need(":");
                    f.Params.Add((n, ParseType()));
                } while (Match(","));
            }
            Need(")"); Need(":"); f.Ret = ParseType();
            f.Body = ParseBlock();
            if (fnIndex.ContainsKey(f.Name)) Error("duplicate function " + f.Name);
            fnIndex.Add(f.Name, funcs.Count); funcs.Add(f);
        }
        if (funcs.Count == 0) throw new Exception("No functions defined.");
        for (int i = 0; i < funcs.Count; i++)
        {
            Fn f = funcs[i];
            f.ParamCount = f.Params.Count;
            for (int j = 0; j < f.Params.Count; j++) f.Vars[f.Params[j].name] = j;
            f.Code = new List<byte>();
            EmitStmt(f, f.Body);
            if (f.Ret != "void" && (f.Code.Count == 0 || f.Code[f.Code.Count - 1] != 0x0f))
                throw new Exception("Function '" + f.Name + "' must end with return.");
            f.Code.Add(0x0b);
            bodies.Add(f.Code.ToArray());
        }
        return BuildModule();
    }

    string ParseType()
    {
        Token x = NeedId();
        if (x.Text != "i32" && x.Text != "f64" && x.Text != "bool" && x.Text != "void")
            throw new Exception("Line " + x.Line + ": unsupported type " + x.Text);
        return x.Text == "bool" ? "i32" : x.Text;
    }

    Block ParseBlock()
    {
        Need("{"); Block b = new Block();
        while (!Is("}") && !Is("<eof>")) b.Items.Add(ParseStmt());
        Need("}"); return b;
    }

    Stmt ParseStmt()
    {
        if (Is("{")) return ParseBlock();
        if (Match("let") || Match("const"))
        {
            string n = NeedId().Text; Need(":"); string ty = ParseType();
            Expr? v = Match("=") ? ParseExpr() : null; Match(";");
            return new Decl { Name = n, Type = ty, Value = v };
        }
        if (Match("return"))
        {
            Expr? ee = Is(";") || Is("}") ? null : ParseExpr(); Match(";"); return new Ret { E = ee };
        }
        if (Match("if"))
        {
            Need("("); Expr c = ParseExpr(); Need(")");
            Stmt y = ParseStmt(); Stmt n = Match("else") ? ParseStmt() : new Block();
            return new If { Cond = c, Yes = y, No = n };
        }
        if (Match("while"))
        {
            Need("("); Expr c = ParseExpr(); Need(")"); return new While { Cond = c, Body = ParseStmt() };
        }
        if (Match("for"))
        {
            Need("("); Stmt? init = null;
            if (!Is(";"))
            {
                if (Match("let") || Match("const"))
                {
                    string n = NeedId().Text; Need(":"); string ty = ParseType();
                    Expr? v = Match("=") ? ParseExpr() : null; init = new Decl { Name = n, Type = ty, Value = v };
                }
                else init = new ExprStmt { E = ParseExpr() };
            }
            Need(";"); Expr? cond = Is(";") ? null : ParseExpr(); Need(";");
            Expr? step = Is(")") ? null : ParseExpr(); Need(")");
            return new For { Init = init, Cond = cond, Step = step, Body = ParseStmt() };
        }
        Expr e = ParseExpr(); Match(";"); return new ExprStmt { E = e };
    }

    Expr ParseExpr(int min = 0)
    {
        Expr left;
        Token tok = Cur;
        if (Match("!") || Match("-") || Match("+"))
            left = new Unary { Op = tok.Text, E = ParseExpr(8), Line = tok.Line };
        else if (Match("(")) { left = ParseExpr(); Need(")"); }
        else if (Cur.Kind == "num") { left = new Num { V = Take().Text, Line = tok.Line }; }
        else if (Cur.Kind == "id")
        {
            string name = Take().Text;
            if (Match("("))
            {
                Call c = new Call { Name = name, Line = tok.Line };
                if (!Is(")")) do { c.Args.Add(ParseExpr()); } while (Match(","));
                Need(")"); left = c;
            }
            else left = new Var { Name = name, Line = tok.Line };
        }
        else { Error("expected expression"); return null!; }

        while (true)
        {
            if (Is("++") || Is("--"))
            {
                string inc = Take().Text;
                if (!(left is Var)) Error("increment target must be a variable");
                Expr old = left;
                left = new Binary { Op = "=", A = old, B = new Binary { Op = inc == "++" ? "+" : "-", A = old, B = new Num { V = "1", Line = tok.Line }, Line = tok.Line }, Line = tok.Line };
                continue;
            }
            string op = Cur.Text;
            int prec = Precedence(op);
            if (prec < min) break;
            Take();
            if (op == "=" || op.EndsWith("=") && op != "==" && op != "!=" && op != "<=" && op != ">=")
            {
                if (!(left is Var)) Error("assignment target must be a variable");
                Expr rhs = ParseExpr(prec);
                left = new Binary { Op = op, A = left, B = rhs, Line = tok.Line };
            }
            else
            {
                Expr rhs = ParseExpr(prec + 1);
                left = new Binary { Op = op, A = left, B = rhs, Line = tok.Line };
            }
        }
        return left;
    }

    static int Precedence(string op)
    {
        switch (op)
        {
            case "=": case "+=": case "-=": case "*=": case "/=": return 1;
            case "||": return 2;
            case "&&": return 3;
            case "==": case "!=": return 4;
            case "<": case ">": case "<=": case ">=": return 5;
            case "+": case "-": return 6;
            case "*": case "/": case "%": return 7;
            default: return -1;
        }
    }

    void EmitStmt(Fn f, Stmt s)
    {
        if (s is Block b) { foreach (Stmt x in b.Items) EmitStmt(f, x); return; }
        if (s is Decl d)
        {
            if (f.Vars.ContainsKey(d.Name)) throw new Exception("Variable already declared: " + d.Name);
            int idx = f.ParamCount + f.LocalTypes.Count; f.Vars[d.Name] = idx; f.LocalTypes.Add(d.Type);
            if (d.Value != null) { EmitExpr(f, d.Value); f.Code.Add((byte)(d.Type == "f64" ? 0x21 : 0x21)); U32(f.Code, (uint)idx); }
            return;
        }
        if (s is ExprStmt es) { EmitExpr(f, es.E); if (ExprType(f, es.E) != "void") f.Code.Add(0x1a); return; }
        if (s is Ret r) { if (r.E != null) EmitExpr(f, r.E); f.Code.Add(0x0f); return; }
        if (s is If iff)
        {
            EmitExpr(f, iff.Cond); f.Code.Add(0x04); f.Code.Add(VOID);
            EmitStmt(f, iff.Yes);
            if (!(iff.No is Block nb && nb.Items.Count == 0)) { f.Code.Add(0x05); EmitStmt(f, iff.No); }
            f.Code.Add(0x0b); return;
        }
        if (s is While w)
        {
            f.Code.Add(0x02); f.Code.Add(VOID); f.Code.Add(0x03); f.Code.Add(VOID);
            EmitExpr(f, w.Cond); f.Code.Add(0x45); f.Code.Add(0x0d); U32(f.Code, 1);
            EmitStmt(f, w.Body); f.Code.Add(0x0c); U32(f.Code, 0); f.Code.Add(0x0b); f.Code.Add(0x0b); return;
        }
        if (s is For fr)
        {
            if (fr.Init != null) EmitStmt(f, fr.Init);
            f.Code.Add(0x02); f.Code.Add(VOID); f.Code.Add(0x03); f.Code.Add(VOID);
            if (fr.Cond != null) { EmitExpr(f, fr.Cond); f.Code.Add(0x45); f.Code.Add(0x0d); U32(f.Code, 1); }
            EmitStmt(f, fr.Body);
            if (fr.Step != null) { EmitExpr(f, fr.Step); if (ExprType(f, fr.Step) != "void") f.Code.Add(0x1a); }
            f.Code.Add(0x0c); U32(f.Code, 0); f.Code.Add(0x0b); f.Code.Add(0x0b); return;
        }
        throw new Exception("Unsupported statement.");
    }

    void EmitExpr(Fn f, Expr e)
    {
        if (e is Num n)
        {
            if (n.V.Contains("."))
            {
                f.Code.Add(0x44); f.Code.AddRange(BitConverter.GetBytes(double.Parse(n.V, CultureInfo.InvariantCulture)));
            }
            else { f.Code.Add(0x41); S32(f.Code, int.Parse(n.V, CultureInfo.InvariantCulture)); }
            return;
        }
        if (e is Var v)
        {
            if (!f.Vars.TryGetValue(v.Name, out int ix)) throw new Exception("Undefined variable: " + v.Name);
            f.Code.Add(0x20); U32(f.Code, (uint)ix); return;
        }
        if (e is Unary u)
        {
            EmitExpr(f, u.E);
            if (u.Op == "!") { f.Code.Add(0x45); return; }
            if (u.Op == "-")
            {
                if (ExprType(f, u.E) == "f64") f.Code.Add(0x9a);
                else { f.Code.Add(0x41); S32(f.Code, -1); f.Code.Add(0x6c); }
            }
            return;
        }
        if (e is Call c)
        {
            if (!fnIndex.TryGetValue(c.Name, out int ix)) throw new Exception("Unknown function: " + c.Name);
            Fn target = funcs[ix];
            if (target.Params.Count != c.Args.Count) throw new Exception("Wrong argument count for " + c.Name);
            for (int i = 0; i < c.Args.Count; i++) EmitExpr(f, c.Args[i]);
            f.Code.Add(0x10); U32(f.Code, (uint)ix); return;
        }
        if (e is Binary x)
        {
            if (x.Op == "=" || x.Op.EndsWith("=") && x.Op != "==" && x.Op != "!=" && x.Op != "<=" && x.Op != ">=")
            {
                Var vv = (Var)x.A;
                if (!f.Vars.TryGetValue(vv.Name, out int ix)) throw new Exception("Undefined variable: " + vv.Name);
                if (x.Op != "=") { f.Code.Add(0x20); U32(f.Code, (uint)ix); }
                EmitExpr(f, x.B);
                if (x.Op != "=") f.Code.Add(ArithmeticOpcode(x.Op.Substring(0, 1), ExprType(f, x.A)));
                f.Code.Add(0x22); U32(f.Code, (uint)ix); return;
            }
            EmitExpr(f, x.A); EmitExpr(f, x.B);
            string ty = ExprType(f, x.A) == "f64" || ExprType(f, x.B) == "f64" ? "f64" : "i32";
            f.Code.Add(ArithmeticOpcode(x.Op, ty)); return;
        }
        throw new Exception("Unsupported expression.");
    }

    string ExprType(Fn f, Expr e)
    {
        if (e is Num n) return n.V.Contains(".") ? "f64" : "i32";
        if (e is Var v && f.Vars.TryGetValue(v.Name, out int ix))
            return ix < f.ParamCount ? f.Params[ix].type : f.LocalTypes[ix - f.ParamCount];
        if (e is Binary b && new[] { "==", "!=", "<", ">", "<=", ">=", "&&", "||" }.Contains(b.Op)) return "i32";
        if (e is Binary bb) return ExprType(f, bb.A) == "f64" || ExprType(f, bb.B) == "f64" ? "f64" : "i32";
        if (e is Unary u) return u.Op == "!" ? "i32" : ExprType(f, u.E);
        if (e is Call c && fnIndex.ContainsKey(c.Name)) return funcs[fnIndex[c.Name]].Ret;
        return "i32";
    }

    byte ArithmeticOpcode(string op, string ty)
    {
        bool d = ty == "f64";
        switch (op)
        {
            case "+": return d ? (byte)0xa0 : (byte)0x6a;
            case "-": return d ? (byte)0xa1 : (byte)0x6b;
            case "*": return d ? (byte)0xa2 : (byte)0x6c;
            case "/": return d ? (byte)0xa3 : (byte)0x6d;
            case "%": return 0x6f;
            case "==": return d ? (byte)0x61 : (byte)0x46;
            case "!=": return d ? (byte)0x62 : (byte)0x47;
            case "<": return d ? (byte)0x63 : (byte)0x48;
            case ">": return d ? (byte)0x64 : (byte)0x4a;
            case "<=": return d ? (byte)0x65 : (byte)0x4c;
            case ">=": return d ? (byte)0x66 : (byte)0x4e;
            case "&&": return 0x71;
            case "||": return 0x72;
            default: throw new Exception("Unsupported operator: " + op);
        }
    }

    byte[] BuildModule()
    {
        List<byte> module = new List<byte> { 0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00 };
        List<byte> typeSec = new List<byte>(); U32(typeSec, (uint)funcs.Count);
        foreach (Fn f in funcs)
        {
            typeSec.Add(0x60); U32(typeSec, (uint)f.Params.Count);
            foreach (var p in f.Params) typeSec.Add(ValType(p.type));
            U32(typeSec, f.Ret == "void" ? 0u : 1u);
            if (f.Ret != "void") typeSec.Add(ValType(f.Ret));
        }
        Section(module, 1, typeSec);
        List<byte> fnSec = new List<byte>(); U32(fnSec, (uint)funcs.Count);
        for (int i = 0; i < funcs.Count; i++) U32(fnSec, (uint)i);
        Section(module, 3, fnSec);
        List<byte> exportSec = new List<byte>(); var exported = funcs.Select((f, i) => new { F = f, I = i }).Where(x => x.F.Exported).ToList();
        U32(exportSec, (uint)exported.Count);
        foreach (var item in exported)
        {
            byte[] name = Encoding.UTF8.GetBytes(item.F.Name); U32(exportSec, (uint)name.Length);
            exportSec.AddRange(name); exportSec.Add(0x00); U32(exportSec, (uint)item.I);
        }
        Section(module, 7, exportSec);
        List<byte> codeSec = new List<byte>(); U32(codeSec, (uint)funcs.Count);
        for (int i = 0; i < funcs.Count; i++)
        {
            Fn f = funcs[i]; List<byte> body = new List<byte>();
            // Locals are grouped by WebAssembly value type.
            var groups = new List<(string type, int count)>();
            foreach (string lt in f.LocalTypes)
            {
                if (groups.Count > 0 && groups[groups.Count - 1].type == lt) { var last = groups[groups.Count - 1]; groups[groups.Count - 1] = (last.type, last.count + 1); }
                else groups.Add((lt, 1));
            }
            U32(body, (uint)groups.Count);
            foreach (var g in groups) { U32(body, (uint)g.count); body.Add(ValType(g.type)); }
            body.AddRange(bodies[i]);
            U32(codeSec, (uint)body.Count); codeSec.AddRange(body);
        }
        Section(module, 10, codeSec);
        return module.ToArray();
    }

    static byte ValType(string t) { return t == "f64" ? F64 : I32; }
    static void Section(List<byte> dst, byte id, List<byte> data) { dst.Add(id); U32(dst, (uint)data.Count); dst.AddRange(data); }
    static void U32(List<byte> b, uint v) { do { byte x = (byte)(v & 0x7f); v >>= 7; if (v != 0) x |= 0x80; b.Add(x); } while (v != 0); }
    static void S32(List<byte> b, int v)
    {
        bool more;
        do { byte x = (byte)(v & 0x7f); v >>= 7; more = !((v == 0 && (x & 0x40) == 0) || (v == -1 && (x & 0x40) != 0)); if (more) x |= 0x80; b.Add(x); } while (more);
    }

    Token Cur => t[p];
    Token Take() => t[p++];
    bool Is(string x) => Cur.Text == x;
    bool Match(string x) { if (!Is(x)) return false; p++; return true; }
    Token Need(string x) { if (!Is(x)) Error("expected '" + x + "', found '" + Cur.Text + "'"); return Take(); }
    Token NeedId() { if (Cur.Kind != "id") Error("expected identifier"); return Take(); }
    void Error(string m) { throw new Exception("Line " + Cur.Line + ": " + m); }
}
