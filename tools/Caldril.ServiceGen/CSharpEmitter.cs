using System.Globalization;
using System.Text;

namespace Caldril.ServiceGen;

// The .NET side of a contract: the interface a host implements, the dispatcher
// that decodes a request and calls it, and the error codes it may answer with.
//
// The shape follows from what the ABI demands of a service (// D6). on_request runs on an isolate thread and must not block, so every
// operation is a ValueTask and nothing is offered synchronously. A managed
// exception escaping an [UnmanagedCallersOnly] callback ends the process
// rather than becoming a status code, so the dispatcher catches everything and
// turns what it cannot name into the reserved Unhandled error: dropping the
// request instead would trap PeerTerminated in the program, which is far too
// violent an answer to a bug in one operation. The request is decoded into
// managed values before the first await, both because a decoded request is
// what an implementation wants and because holding the machine's bytes across
// an await is not worth the copy it saves.
public static class CSharpEmitter
{
    public const string DefaultDirectory = "hosting/dotnet/Caldril.Hosting/Services";

    public const string DefaultNamespace = "Caldril.Hosting.Services";

    private static readonly Dictionary<string, string> rightConstants =
        new(StringComparer.Ordinal)
        {
            ["invoke"] = "ServiceRights.Invoke",
            ["read"] = "ServiceRights.Read",
            ["write"] = "ServiceRights.Write",
        };

    public static string FileName(ServiceContract contract) => contract.ClassName + ".cs";

    public static string Render(
        ServiceContract contract, string namespaceName = DefaultNamespace)
    {
        var name = contract.ClassName;
        var text = new StringBuilder();
        text.Append(CultureInfo.InvariantCulture, $$"""
            // The {{contract.Service}} world service, for a .NET host.
            //
            // Generated from the {{contract.Service}} service contract by
            // Caldril.ServiceGen. Do not edit.

            using System;{{CollectionsUsing(contract)}}
            using System.Threading;
            using System.Threading.Tasks;{{HostingUsing(namespaceName)}}

            namespace {{namespaceName}};

            // Error codes this service may answer with. A service answers only
            // these; anything else an operation throws becomes Unhandled.
            public static class {{name}}Errors
            {

            """);
        foreach (var error in contract.Errors)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"    public const int {error.Name} = {error.Code};\n");
        }
        text.Append(CultureInfo.InvariantCulture, $$"""
                /// <summary>An operation threw something this contract does not name.</summary>
                public const int Unhandled = ServiceErrors.Unhandled;
            }

            /// <summary>The {{contract.Service}} service, as a .NET host implements it.</summary>
            /// <remarks>
            /// Every operation is asynchronous because the machine calls it on an
            /// isolate thread that must not block. Throw
            /// <see cref="ServiceErrorException"/> to answer with one of
            /// <see cref="{{name}}Errors"/>; anything else becomes
            /// <see cref="{{name}}Errors.Unhandled"/>. The cancellation token fires
            /// when the requester stops waiting, so long work should observe it.
            /// </remarks>
            public interface I{{name}}
            {

            """);
        foreach (var operation in contract.Operations)
        {
            var parameters = operation.Request
                .Select(field => $"{CSharpType(field.Type)} {Camel(field.Name)}")
                .Append("CancellationToken cancellationToken");
            text.Append(CultureInfo.InvariantCulture,
                $"    {ReturnType(operation)} {ServiceContracts.Pascal(operation.Name)}Async(" +
                $"{string.Join(", ", parameters)});\n");
        }
        text.Append("}\n");

        RenderTypes(text, contract);
        RenderDispatcher(text, contract);
        RenderStub(text, contract);
        // Raw literals take the line endings of this file's checkout.
        return text.ToString().ReplaceLineEndings("\n");
    }

    // The generated code is built on the hosting library's wire codec and
    // dispatch types. A namespace inside Caldril.Hosting sees them already; one
    // outside it, which is where a host's own service lands, has to say so.
    // Only a contract with record types renders a list, so a scalar-only
    // contract keeps exactly the usings it had before records existed.
    private static string CollectionsUsing(ServiceContract contract) =>
        contract.Types.Count == 0 ? string.Empty : "\nusing System.Collections.Generic;";

    private static string HostingUsing(string namespaceName) =>
        namespaceName.Equals(HostingNamespace, StringComparison.Ordinal) ||
        namespaceName.StartsWith(HostingNamespace + ".", StringComparison.Ordinal)
            ? string.Empty
            : "\nusing " + HostingNamespace + ";";

    private const string HostingNamespace = "Caldril.Hosting";

    // A contract's record types, as C# records, and the codec that reads and
    // writes them. A record is encoded as its fields in order with nothing
    // around them, so its codec is the same walk the dispatcher does over an
    // operation's fields - which is the point of the format: there is one rule
    // and it applies at every level.
    private static void RenderTypes(StringBuilder text, ServiceContract contract)
    {
        if (Shapes(contract).Count == 0)
            return;

        foreach (var type in contract.Types)
        {
            var parameters = string.Join(
                ", ",
                type.Fields.Select(field =>
                    $"{CSharpType(field.Type)} {ServiceContracts.Pascal(field.Name)}"));
            text.Append(CultureInfo.InvariantCulture,
                $"\n/// <summary>The {contract.Service} contract's {type.Name} record.</summary>\n");
            text.Append(CultureInfo.InvariantCulture,
                $"public sealed record {type.Name}({parameters});\n");
        }

        text.Append(CultureInfo.InvariantCulture,
            $"\n/// <summary>Reads and writes the {contract.Service} contract's record types.</summary>\n");
        text.Append(CultureInfo.InvariantCulture,
            $"public static class {contract.ClassName}Wire\n{{\n");

        // Every shape any field mentions, innermost first, so a codec is
        // emitted before the one that calls it.
        foreach (var shape in Shapes(contract))
            RenderCodec(text, contract, shape);

        TrimTrailingBlankLine(text);
        text.Append("}\n");
    }

    private static void RenderCodec(StringBuilder text, ServiceContract contract, WireType shape)
    {
        var name = CodecName(shape);
        var type = CSharpType(shape);

        if (shape is WireType.List list)
        {
            var element = CSharpType(list.Element);
            text.Append(CultureInfo.InvariantCulture,
                $"    public static {type} Read{name}(ref ServiceReader reader)\n");
            text.Append("    {\n");
            text.Append("        var count = reader.ReadCount();\n");
            text.Append(CultureInfo.InvariantCulture, $"        var values = new {element}[count];\n");
            text.Append("        for (var index = 0; index < count; index++)\n");
            text.Append(CultureInfo.InvariantCulture,
                $"            values[index] = {ReadShape(list.Element)};\n");
            text.Append("        return values;\n");
            text.Append("    }\n\n");
            text.Append(CultureInfo.InvariantCulture,
                $"    public static void Write{name}(ServiceWriter writer, {type} value)\n");
            text.Append("    {\n");
            text.Append("        writer.WriteCount(value.Count);\n");
            text.Append("        foreach (var element in value)\n");
            text.Append(CultureInfo.InvariantCulture,
                $"            {WriteShape(list.Element, "element")};\n");
            text.Append("    }\n\n");
            return;
        }

        var record = contract.Types.Single(
            candidate => candidate.Name.Equals(((WireType.Record)shape).Name, StringComparison.Ordinal));
        // A record's fields are read left to right, and C# evaluates
        // constructor arguments in that order, so reading them inline is safe
        // and says the layout in one line.
        var reads = string.Join(
            ", ",
            record.Fields.Select(field => ReadShape(WireType.Parse(field.Type))));
        text.Append(CultureInfo.InvariantCulture,
            $"    public static {type} Read{name}(ref ServiceReader reader) =>\n        new({reads});\n\n");
        text.Append(CultureInfo.InvariantCulture,
            $"    public static void Write{name}(ServiceWriter writer, {type} value)\n");
        text.Append("    {\n");
        foreach (var field in record.Fields)
        {
            var member = "value." + ServiceContracts.Pascal(field.Name);
            text.Append(CultureInfo.InvariantCulture,
                $"        {WriteShape(WireType.Parse(field.Type), member)};\n");
        }
        text.Append("    }\n\n");
    }

    private static string ReadShape(WireType shape) =>
        shape is WireType.Scalar scalar
            ? "reader." + ReadCall(scalar.Name)
            : $"Read{CodecName(shape)}(ref reader)";

    private static string WriteShape(WireType shape, string value) =>
        shape is WireType.Scalar scalar
            ? $"writer.{WriteCall(scalar.Name, value)}"
            : $"Write{CodecName(shape)}(writer, {value})";

    // Every composite shape the contract mentions, each once, with the shapes
    // a shape contains coming first.
    private static List<WireType> Shapes(ServiceContract contract)
    {
        var ordered = new List<WireType>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        void Visit(WireType shape)
        {
            switch (shape)
            {
                case WireType.Scalar:
                    return;
                case WireType.List list:
                    Visit(list.Element);
                    break;
                case WireType.Record record:
                    var declared = contract.Types.Single(
                        type => type.Name.Equals(record.Name, StringComparison.Ordinal));
                    foreach (var field in declared.Fields)
                        Visit(WireType.Parse(field.Type));
                    break;
            }
            if (seen.Add(CodecName(shape)))
                ordered.Add(shape);
        }

        foreach (var type in contract.Types)
            Visit(new WireType.Record(type.Name));
        foreach (var operation in contract.Operations)
        {
            foreach (var field in operation.Request.Concat(operation.Response))
                Visit(WireType.Parse(field.Type));
        }

        return ordered;
    }

    private static void RenderDispatcher(StringBuilder text, ServiceContract contract)
    {
        var name = contract.ClassName;
        var reportsBadRequest = contract.Errors.Any(error => error.Name == "BadRequest") &&
            contract.Operations.Any(operation => operation.Request.Count > 0);
        var domain = string.Join(
            " | ",
            ServiceContracts.RightsDomain(contract)
                .Select(right => rightConstants[right])
                .Append("ServiceRights.Delegate"));
        text.Append(CultureInfo.InvariantCulture, $$"""

            /// <summary>Decodes {{contract.Service}} requests and calls an <see cref="I{{name}}"/>.</summary>
            public sealed class {{name}}Dispatcher : IServiceDispatcher
            {
                /// <summary>The service kind this contract is registered under.</summary>
                public const byte Kind = {{contract.Kind}};

                /// <summary>FNV-1a of "{{ServiceContracts.QualifiedName(contract)}}".</summary>
                public const uint ContractId = {{ServiceContracts.ContractId(contract)}}u;

                public const uint Version = {{contract.Version}}u;

                private readonly I{{name}} service;

                public {{name}}Dispatcher(I{{name}} service) =>
                    this.service = service ?? throw new ArgumentNullException(nameof(service));

                public ServiceContractDescriptor Contract { get; } = new(
                    Kind,
                    ContractId,
                    Version,
                    {{domain}},
                    [

            """);
        foreach (var operation in contract.Operations)
        {
            var rights = string.Join(" | ", operation.Rights.Select(right => rightConstants[right]));
            text.Append(CultureInfo.InvariantCulture,
                $"            new({operation.Op}u, {rights}{(operation.Waits ? ", Waits: true" : "")}),  // {operation.Name}\n");
        }
        text.Append("""
                    ]);

                public async ValueTask<ServiceAnswer> InvokeAsync(
                    uint op, byte[] request, CancellationToken cancellationToken)
                {

            """);
        if (reportsBadRequest)
            text.Append("        var decodingRequest = false;\n");
        text.Append("""
                    try
                    {
                        switch (op)
                        {

            """);
        foreach (var operation in contract.Operations)
            RenderCase(text, contract, operation, reportsBadRequest);
        text.Append(CultureInfo.InvariantCulture, $$"""
                            default:
                                // The machine admits only operations this contract
                                // declares, so reaching here means the dispatcher and
                                // the registered contract disagree.
                                return ServiceAnswer.Error({{name}}Errors.Unhandled);
                        }
                    }

            """);
        if (reportsBadRequest)
        {
            text.Append(CultureInfo.InvariantCulture, $$"""
                    // SERVICE-IO-004(2): malformed wire fields use the contract's BadRequest.
                    catch (ServiceRequestFormatException) when (decodingRequest)
                    {
                        return ServiceAnswer.Error({{name}}Errors.BadRequest);
                    }

            """);
        }
        text.Append(CultureInfo.InvariantCulture, $$"""
                    catch (ServiceErrorException failure)
                    {
                        return ServiceAnswer.Error(failure.Code);
                    }
                    catch (OperationCanceledException)
                    {
                        // The requester already stopped waiting; the machine has
                        // ended the request and discards whatever arrives.
                        return ServiceAnswer.Error({{name}}Errors.Unhandled);
                    }
                    catch (Exception)
                    {
                        return ServiceAnswer.Error({{name}}Errors.Unhandled);
                    }
                }
            }

            """);
    }

    private static void RenderCase(
        StringBuilder text, ServiceContract contract, ServiceOperation operation, bool reportsBadRequest)
    {
        text.Append(CultureInfo.InvariantCulture, $"                case {operation.Op}u:\n");
        text.Append("                {\n");
        if (operation.Request.Count > 0)
        {
            if (reportsBadRequest)
                text.Append("                    decodingRequest = true;\n");
            text.Append("                    var reader = new ServiceReader(request);\n");
            foreach (var field in operation.Request)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"                    var {Camel(field.Name)} = {ReadExpression(contract, field.Type)};\n");
            }
            if (reportsBadRequest)
                text.Append("                    decodingRequest = false;\n");
        }
        var arguments = operation.Request
            .Select(field => Camel(field.Name))
            .Append("cancellationToken");
        var call = $"service.{ServiceContracts.Pascal(operation.Name)}Async({string.Join(", ", arguments)})";

        if (operation.Response.Count == 0)
        {
            text.Append(CultureInfo.InvariantCulture,
                $"                    await {call}.ConfigureAwait(false);\n");
            text.Append("                    return ServiceAnswer.Response([]);\n");
            text.Append("                }\n\n");
            return;
        }

        var response = operation.Response[0];
        text.Append(CultureInfo.InvariantCulture,
            $"                    var result = await {call}.ConfigureAwait(false);\n");
        text.Append("                    var writer = new ServiceWriter();\n");
        text.Append(CultureInfo.InvariantCulture,
            $"                    {WriteStatement(contract, response.Type, "result")};\n");
        text.Append("                    return ServiceAnswer.Response(writer.ToArray());\n");
        text.Append("                }\n\n");
    }

    // A stub lets a Caldril program run with no implementation behind the
    // service: every operation answers the empty value of its type rather than
    // trapping PeerTerminated, which is what a program under test wants.
    private static void RenderStub(StringBuilder text, ServiceContract contract)
    {
        var name = contract.ClassName;
        text.Append(CultureInfo.InvariantCulture, $$"""

            /// <summary>An <see cref="I{{name}}"/> that answers every operation with a default.</summary>
            /// <remarks>For running a Caldril program with no real service behind it.</remarks>
            public class {{name}}Stub : I{{name}}
            {

            """);
        foreach (var operation in contract.Operations)
        {
            var parameters = operation.Request
                .Select(field => $"{CSharpType(field.Type)} {Camel(field.Name)}")
                .Append("CancellationToken cancellationToken");
            var signature =
                $"    public virtual {ReturnType(operation)} {ServiceContracts.Pascal(operation.Name)}Async(" +
                $"{string.Join(", ", parameters)}) =>";
            text.Append(CultureInfo.InvariantCulture, $"{signature}\n");
            text.Append(CultureInfo.InvariantCulture,
                $"        {StubValue(contract, operation)};\n\n");
        }
        TrimTrailingBlankLine(text);
        text.Append("}\n");
    }

    private static string StubValue(ServiceContract contract, ServiceOperation operation)
    {
        if (operation.Response.Count == 0)
            return "ValueTask.CompletedTask";
        var type = operation.Response[0].Type;
        return $"ValueTask.FromResult<{CSharpType(type)}>({EmptyValue(contract, WireType.Parse(type))})";
    }

    // The empty value of a type. A record's is the record whose every field is
    // empty, which is what keeps the stub's promise - answer rather than trap -
    // once a response can be a record.
    private static string EmptyValue(ServiceContract contract, WireType type)
    {
        switch (type)
        {
            case WireType.Scalar scalar:
                return scalar.Name switch
                {
                    "i32" => "0",
                    "i64" => "0L",
                    "f32" => "0f",
                    "f64" => "0d",
                    "string" => "string.Empty",
                    _ => "[]"
                };
            case WireType.List:
                return "[]";
            case WireType.Record record:
                var declared = contract.Types.Single(
                    candidate => candidate.Name.Equals(record.Name, StringComparison.Ordinal));
                var fields = declared.Fields.Select(
                    field => EmptyValue(contract, WireType.Parse(field.Type)));
                return $"new {record.Name}({string.Join(", ", fields)})";
            default:
                return "[]";
        }
    }

    private static string ReturnType(ServiceOperation operation) =>
        operation.Response.Count == 0
            ? "ValueTask"
            : $"ValueTask<{CSharpType(operation.Response[0].Type)}>";

    private static string ReadCall(string type) => type switch
    {
        "i32" => "ReadInt32()",
        "i64" => "ReadInt64()",
        "f32" => "ReadSingle()",
        "f64" => "ReadDouble()",
        "string" => "ReadString()",
        _ => "ReadBytes()"
    };

    // What to read one field with. A scalar is a call on the reader itself; a
    // record or a list is a call on the generated codec, which takes the
    // reader by reference because it is a struct holding the cursor.
    private static string ReadExpression(ServiceContract contract, string type)
    {
        var parsed = WireType.Parse(type);
        return parsed is WireType.Scalar scalar
            ? "reader." + ReadCall(scalar.Name)
            : $"{contract.ClassName}Wire.Read{CodecName(parsed)}(ref reader)";
    }

    private static string WriteStatement(ServiceContract contract, string type, string value)
    {
        var parsed = WireType.Parse(type);
        return parsed is WireType.Scalar scalar
            ? $"writer.{WriteCall(scalar.Name, value)}"
            : $"{contract.ClassName}Wire.Write{CodecName(parsed)}(writer, {value})";
    }

    // A codec's name says the shape it carries, so nested lists do not collide:
    // Point, PointList, PointListList.
    private static string CodecName(WireType type) => type switch
    {
        WireType.Scalar scalar => ServiceContracts.Pascal(scalar.Name),
        WireType.Record record => record.Name,
        WireType.List list => CodecName(list.Element) + "List",
        _ => "Bytes"
    };

    private static string WriteCall(string type, string value) => type switch
    {
        "i32" => $"WriteInt32({value})",
        "i64" => $"WriteInt64({value})",
        "f32" => $"WriteSingle({value})",
        "f64" => $"WriteDouble({value})",
        "string" => $"WriteString({value})",
        _ => $"WriteBytes({value})"
    };

    private static string CSharpType(string type) => CSharpType(WireType.Parse(type));

    private static string CSharpType(WireType type) => type switch
    {
        WireType.Scalar scalar => scalar.Name switch
        {
            "i32" => "int",
            "i64" => "long",
            "f32" => "float",
            "f64" => "double",
            "string" => "string",
            _ => "byte[]"
        },
        WireType.Record record => record.Name,
        WireType.List list => $"IReadOnlyList<{CSharpType(list.Element)}>",
        _ => "byte[]"
    };

    // Caldril field names are already camel case; this guards the odd one that is
    // not, and keeps a field named like a C# keyword compiling.
    private static string Camel(string name)
    {
        var camel = string.Concat(char.ToLowerInvariant(name[0]).ToString(), name[1..]);
        return IsKeyword(camel) ? "@" + camel : camel;
    }

    private static bool IsKeyword(string name) => name is
        "abstract" or "as" or "base" or "bool" or "break" or "byte" or "case" or "catch" or
        "char" or "checked" or "class" or "const" or "continue" or "decimal" or "default" or
        "delegate" or "do" or "double" or "else" or "enum" or "event" or "explicit" or
        "extern" or "false" or "finally" or "fixed" or "float" or "for" or "foreach" or
        "goto" or "if" or "implicit" or "in" or "int" or "interface" or "internal" or "is" or
        "lock" or "long" or "namespace" or "new" or "null" or "object" or "operator" or
        "out" or "override" or "params" or "private" or "protected" or "public" or
        "readonly" or "ref" or "return" or "sbyte" or "sealed" or "short" or "sizeof" or
        "stackalloc" or "static" or "string" or "struct" or "switch" or "this" or "throw" or
        "true" or "try" or "typeof" or "uint" or "ulong" or "unchecked" or "unsafe" or
        "ushort" or "using" or "virtual" or "void" or "volatile" or "while";

    private static void TrimTrailingBlankLine(StringBuilder text)
    {
        while (text.Length >= 2 && text[^1] == '\n' && text[^2] == '\n')
            text.Length--;
    }
}
