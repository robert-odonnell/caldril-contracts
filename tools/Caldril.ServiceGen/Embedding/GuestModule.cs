using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Caldril.ServiceGen.Embedding;

// The Roslyn generator and the JSON contract tool both use this description.
// Fields follow wire order, including fields of a positional record.
internal sealed record Field(string Name, FieldType Type);
internal sealed record FieldType(string Wire, Field[]? Fields = null);
internal sealed record Operation(string Name, uint Id, uint Rights, bool Waits, Field[] Parameters, FieldType Result);

internal static class GuestModule
{
    // The service kind can be chosen when a .NET host binds the service. No user-provided
    // text is substituted in a client. The placeholder only represents a numeric kind.
    internal const string KindToken = "@@KIND@@";

    internal static string QualifiedName(string name) => "rill.service." + name;

    internal static uint ContractId(string name)
    {
        uint id = 2166136261u;
        foreach (var value in Encoding.UTF8.GetBytes(QualifiedName(name)))
            id = unchecked((id ^ value) * 16777619u);
        return id;
    }

    internal static bool Identifier(string? text) =>
        !string.IsNullOrEmpty(text) && text![0] is >= 'a' and <= 'z' &&
        text.All(static ch => ch is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '_') &&
        text is not ("constructor" or "class" or "function" or "return" or "void" or "var" or
            "const" or "let" or "export" or "import" or "break" or "new" or "for" or "if" or "else" or
            "try" or "catch" or "finally" or "throw" or "default" or "switch" or "case" or "continue" or
            "delete" or "debugger" or "extends" or "enum" or "false" or "true" or "null" or "this" or
            "yield" or "await" or "while" or "do" or "in" or "instanceof" or "with" or "super" or
            "typeof" or "arguments" or "eval" or "interface" or "public" or "private" or "protected" or
            "static" or "implements" or "package");

    private static string Number(uint value) => value.ToString(CultureInfo.InvariantCulture);

    // The contract stores unsigned IDs. service_request accepts their signed i32
    // representation, including the high bit, just like the clock and file clients.
    private static string Cell(uint value) => unchecked((int)value).ToString(CultureInfo.InvariantCulture);

    private static string TypeName(FieldType type) => type.Wire switch
    {
        "string" => "string",
        "bytes" => "Uint8Array",
        "bool" => "boolean",
        "void" => "void",
        "record" => "{ " + string.Join("; ", type.Fields!.Select(Declaration)) + " }",
        "i32" or "f32" or "f64" or "i64" => "number",
        _ => throw new ArgumentException("Unsupported guest field " + type.Wire),
    };

    private static string Declaration(Field field) => Identifier(field.Name)
        ? field.Name + ": " + TypeName(field.Type)
        : throw new ArgumentException("Invalid guest field name " + field.Name);

    // spec: CONTRACT-SERVICE-004(1)
    internal static string Render(string name, string kind, uint version, IReadOnlyList<Operation> operations)
    {
        if (!Identifier(name))
            throw new ArgumentException("Invalid guest service name " + name);
        var prefix = "_cd" + kind;
        var result = new StringBuilder();
        result.Append("/** @intrinsic service_request */\ndeclare function ").Append(prefix)
            .Append("Send(kind: number, id: number, version: number, op: number, bytes: Uint8Array, timeout: number): number | Uint8Array;\n")
            .Append("/** @intrinsic string_to_bytes_utf8 */\ndeclare function ").Append(prefix)
            .Append("Encode(text: string): Uint8Array;\n")
            .Append("/** @intrinsic string_from_bytes_utf8 */\ndeclare function ").Append(prefix)
            .Append("Decode(bytes: Uint8Array): string;\n")
            .Append("class ").Append(prefix).Append("Service {\n");
        foreach (var operation in operations)
        {
            if (!Identifier(operation.Name))
                throw new ArgumentException("Invalid guest operation name " + operation.Name);
            result.Append("  ").Append(operation.Name).Append('(')
                .Append(string.Join(", ", operation.Parameters.Select(Declaration)))
                .Append("): ").Append(TypeName(operation.Result)).Append(" {\n");
            var writer = new Method(result, prefix);
            writer.WriteRequest(operation.Parameters);
            var call = prefix + "Send(" + kind + ", " + Cell(ContractId(name)) + ", " + Cell(version)
                + ", " + Cell(operation.Id) + ", _request, 0)";
            writer.Line("const _reply = " + call + ";");
            writer.Line("if (typeof _reply === \"number\") throw new Error(\"" + name + "." + operation.Name + " failed\");");
            writer.WriteReply(operation.Result);
            result.Append("  }\n");
        }
        return result.Append("}\nexport const ").Append(name).Append(" = new ").Append(prefix).Append("Service();\n").ToString();
    }

    private sealed class Method(StringBuilder text, string prefix)
    {
        private uint next;
        private readonly List<string> sizes = [];
        private readonly List<string> writes = [];
        internal void Line(string line) => text.Append("    ").Append(line).Append('\n');

        internal void WriteRequest(Field[] fields)
        {
            foreach (var field in fields)
                Write(field.Name, field.Type);
            if (sizes.Count == 0)
            {
                Line("const _request = new Uint8Array(0);");
                return;
            }
            Line("const _request = new Uint8Array(" + string.Join(" + ", sizes) + ");");
            Line("const _out = new DataView(_request.buffer);");
            Line("let _i = 0;");
            foreach (var line in writes)
                Line(line);
        }

        private void Write(string access, FieldType type)
        {
            if (type.Wire == "record")
            {
                foreach (var field in type.Fields!)
                    Write(access + "." + field.Name, field.Type);
                return;
            }
            var value = "_arg" + Number(next++);
            Line("const " + value + " = " + (type.Wire == "string" ? prefix + "Encode(" + access + ")" : access) + ";");
            if (type.Wire is "string" or "bytes")
            {
                sizes.Add("4 + " + value + ".length");
                writes.Add("_out.setUint32(_i, " + value + ".length, true);");
                writes.Add("_request.set(" + value + ", _i + 4);");
                writes.Add("_i += 4 + " + value + ".length;");
                return;
            }
            if (type.Wire == "i32")
                Line("if (!(" + value + " >= -2147483648 && " + value + " <= 2147483647 && " + value + " % 1 === 0)) throw new Error(\"Expected int32\");");
            if (type.Wire == "i64")
            {
                Line("if (!Number.isSafeInteger(" + value + ")) throw new Error(\"Expected safe integer\");");
                writes.Add("_out.setUint32(_i, " + value + ", true);");
                writes.Add("_out.setInt32(_i + 4, Math.floor(" + value + " / 4294967296), true);");
            }
            else
            {
                writes.Add("_out.set" + Suffix(type) + "(_i, " + value + (type.Wire == "bool" ? " ? 1 : 0" : "") + ", true);");
            }
            sizes.Add(Width(type));
            writes.Add("_i += " + Width(type) + ";");
        }

        internal void WriteReply(FieldType type)
        {
            if (type.Wire == "void")
            {
                Line("if (_reply.length !== 0) throw new Error(\"Unexpected reply payload\");");
                return;
            }
            Line("const _in = new DataView(_reply.buffer);");
            Line("let _j = 0;");
            var result = Read(type);
            Line("if (_j !== _reply.length) throw new Error(\"Invalid reply length\");");
            Line("return " + result + ";");
        }

        private string Read(FieldType type)
        {
            if (type.Wire == "record")
            {
                var fields = type.Fields!.Select(field => field.Name + ": " + Read(field.Type));
                return "{ " + string.Join(", ", fields) + " }";
            }
            var id = Number(next++);
            var value = "_ret" + id;
            if (type.Wire is "string" or "bytes")
            {
                var end = "_end" + id;
                Line("const " + end + " = _j + 4 + _in.getUint32(_j, true);");
                Line("if (" + end + " > _reply.length) throw new Error(\"Truncated reply\");");
                var bytes = "_reply.slice(_j + 4, " + end + ")";
                Line("const " + value + " = " + (type.Wire == "string" ? prefix + "Decode(" + bytes + ")" : bytes) + ";");
                Line("_j = " + end + ";");
                return value;
            }
            if (type.Wire == "i64")
            {
                Line("const " + value + " = _in.getInt32(_j + 4, true) * 4294967296 + _in.getUint32(_j, true);");
                Line("if (!Number.isSafeInteger(" + value + ")) throw new Error(\"Expected safe integer\");");
            }
            else
                Line("const " + value + " = _in.get" + Suffix(type) + "(_j, true);");
            Line("_j += " + Width(type) + ";");
            if (type.Wire != "bool")
                return value;
            Line("if (" + value + " !== 0 && " + value + " !== 1) throw new Error(\"Invalid boolean reply\");");
            return value + " === 1";
        }

        private static string Width(FieldType type) => type.Wire is "f64" or "i64" ? "8" : "4";
        private static string Suffix(FieldType type) => type.Wire switch
        {
            "i32" or "bool" => "Int32",
            "f32" => "Float32",
            "f64" => "Float64",
            _ => throw new ArgumentException("Invalid field " + type.Wire),
        };
    }
}
