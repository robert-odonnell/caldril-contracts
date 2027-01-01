using System.Text;
using System.Text.Json;

namespace Caldril.ServiceGen;

// A world-service contract (CONTRACT-SERVICE-004): the service kind, its
// version and error codes, and for each operation its number, the rights that
// admit it, and its request and response fields. The contract is the shared
// artifact every side is generated from, so it is authored first and the VM
// header and the C# host interface follow from it.
public sealed record ServiceContract(
    string Service,
    string ClassName,
    int Kind,
    int Version,
    IReadOnlyList<ServiceError> Errors,
    IReadOnlyList<ServiceOperation> Operations)
{
    // Record types this contract's fields name. A contract that says
    // everything in scalars declares none, which is every contract written
    // before composite fields existed.
    public IReadOnlyList<ServiceRecord> Types { get; init; } = [];
}

// A named group of fields, encoded exactly as a message is: its fields in
// declaration order, inline. A record is not a new idea on the wire. It is the
// rule the message already follows, said again one level down.
public sealed record ServiceRecord(string Name, IReadOnlyList<ServiceField> Fields);

public sealed record ServiceError(string Name, int Code);

public sealed record ServiceOperation(
    string Name,
    int Op,
    IReadOnlyList<string> Rights,
    IReadOnlyList<ServiceField> Request,
    IReadOnlyList<ServiceField> Response)
{
    // Whether other fibers run while a request is parked. Without it, the
    // request holds its fiber's turn until the host answers.
    public bool Waits { get; init; }
}

public sealed record ServiceField(string Name, string Type);

// What a field's type expression says. A scalar is one of the six the wire has
// always had; a record names one of the contract's own declarations; a list is
// a count and then that many elements.
public abstract record WireType
{
    public sealed record Scalar(string Name) : WireType;

    public sealed record Record(string Name) : WireType;

    public sealed record List(WireType Element) : WireType;

    // A type expression is a scalar, a declared record's name, or `list<T>`
    // around any type expression, a list included (CONTRACT-SERVICE-004(12)). Nothing else parses, so a typo in a contract is a refusal
    // and not a field that silently encodes as something else.
    public static WireType Parse(string expression)
    {
        var text = expression?.Trim() ?? string.Empty;
        if (text.StartsWith("list<", StringComparison.Ordinal) &&
            text.EndsWith('>'))
        {
            return new List(Parse(text[5..^1]));
        }
        if (ServiceContracts.FieldTypes.Contains(text))
            return new Scalar(text);
        if (text.Length > 0 && char.IsUpper(text[0]) && text.All(char.IsLetterOrDigit))
            return new Record(text);
        throw new InvalidDataException($"unknown field type {expression}");
    }

    /// <summary>How deeply this type nests; a scalar is one.</summary>
    public int Depth => this switch
    {
        List list => 1 + list.Element.Depth,
        _ => 1
    };

    public override string ToString() => this switch
    {
        Scalar scalar => scalar.Name,
        Record record => record.Name,
        List list => $"list<{list.Element}>",
        _ => string.Empty
    };
}

public static class ServiceContracts
{
    public const string SchemaFileName = "service-contract.schema.json";

    // Every scalar the wire format defines. A fixed scalar has a fixed width;
    // a string or bytes field carries its own four-byte length.
    public static readonly IReadOnlyList<string> FieldTypes =
        ["i32", "i64", "f32", "f64", "string", "bytes"];

    // How deep a field's type may nest. The encoding would nest forever; a
    // generator has to emit a walk for every level, and a reader of the
    // contract has to be able to hold it in their head.
    public const int MaxTypeDepth = 4;

    public static readonly IReadOnlyList<string> RightNames = ["invoke", "read", "write"];

    private static readonly JsonSerializerOptions jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static IReadOnlyList<ServiceContract> Load(string contractsDirectory)
    {
        var contracts = Directory
            .EnumerateFiles(contractsDirectory, "*.json")
            .Where(static path =>
                !Path.GetFileName(path).Equals(SchemaFileName, StringComparison.Ordinal))
            .Select(ReadFile)
            .OrderBy(static contract => contract.Kind)
            .ToArray();
        var duplicate = contracts
            .GroupBy(static contract => contract.Kind)
            .FirstOrDefault(static group => group.Count() > 1);
        if (duplicate is not null)
        {
            throw new InvalidDataException(
                $"two contracts claim service kind {duplicate.Key}: " +
                string.Join(", ", duplicate.Select(static contract => contract.Service)));
        }
        foreach (var contract in contracts)
            Validate(contract);
        // A record type becomes a type of that name in the generated host, so
        // two contracts generated side by side cannot both claim one. Saying so
        // here makes it a contract error with a name in it, rather than a
        // duplicate-definition error in generated code nobody wrote.
        var claimed = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var contract in contracts)
        {
            foreach (var type in contract.Types)
            {
                if (claimed.TryGetValue(type.Name, out var owner))
                {
                    throw new InvalidDataException(
                        $"{contract.Service} and {owner} both declare a record type named {type.Name}");
                }
                claimed.Add(type.Name, contract.Service);
            }
        }
        return contracts;
    }

    private static ServiceContract ReadFile(string path)
    {
        try
        {
            return JsonSerializer.Deserialize<ServiceContract>(File.ReadAllText(path), jsonOptions)
                ?? throw new InvalidDataException($"empty service contract: {path}");
        }
        catch (JsonException error)
        {
            throw new InvalidDataException($"{path} is not a service contract: {error.Message}", error);
        }
    }

    public static void Validate(ServiceContract contract)
    {
        void Require(bool condition, string message)
        {
            if (!condition)
                throw new InvalidDataException($"{contract.Service}: {message}");
        }

        Require(!string.IsNullOrWhiteSpace(contract.Service), "a contract needs a service name");
        Require(!string.IsNullOrWhiteSpace(contract.ClassName), "a contract needs a class name");
        // Kind 0 is "no service" and the range stops at 255 because the wire
        // and manifest encodings carry a kind in one byte. Which half of the
        // range a kind belongs to is a question for whoever registers it, not
        // for the contract: this repository's own contracts stay at or below
        // 15 and that is checked where they are listed, not here, so a third
        // party can validate a contract of its own with the same tool.
        Require(contract.Kind is >= 1 and <= 255, "kind must be in 1..255");
        Require(contract.Version >= 1, "version must be positive");
        Require(contract.Operations.Count > 0, "a service needs at least one operation");
        Require(
            contract.Operations.Select(static op => op.Op).Distinct().Count() == contract.Operations.Count,
            "operation numbers must be unique");
        Require(
            contract.Operations.Select(static op => op.Name).Distinct(StringComparer.Ordinal).Count()
                == contract.Operations.Count,
            "operation names must be unique");
        Require(
            contract.Errors.All(static error => error.Code > 0),
            "service error codes must be positive; negative codes are VM outcomes");
        // int.MaxValue is the reserved Unhandled code a generated host
        // dispatcher answers with when an operation throws something this
        // contract does not name, so no contract may spend it.
        Require(
            contract.Errors.All(static error => error.Code != int.MaxValue),
            $"service error code {int.MaxValue} is reserved for Unhandled");
        Require(
            contract.Errors.Select(static error => error.Code).Distinct().Count() == contract.Errors.Count,
            "service error codes must be unique");
        Require(
            !contract.Errors.Any(static error =>
                error.Name.Equals("Unhandled", StringComparison.Ordinal)),
            "Unhandled is reserved: a generated host dispatcher answers with it when an " +
            "operation throws something the contract does not name");

        var declared = new Dictionary<string, ServiceRecord>(StringComparer.Ordinal);
        foreach (var type in contract.Types)
        {
            Require(
                !string.IsNullOrWhiteSpace(type.Name) && char.IsUpper(type.Name[0]) &&
                    type.Name.All(char.IsLetterOrDigit),
                $"record type names are PascalCase: {type.Name}");
            Require(
                !FieldTypes.Contains(type.Name),
                $"{type.Name} is a scalar's name and cannot name a record");
            Require(!declared.ContainsKey(type.Name), $"two record types are named {type.Name}");
            declared.Add(type.Name, type);
        }

        // Layouts are checked once every name is known, so a record may name
        // one the contract declares after it.
        foreach (var type in contract.Types)
        {
            Require(type.Fields.Count > 0, $"{type.Name}: a record type needs a field");
            RequireLayout(type.Fields, $"record {type.Name}");
        }

        // A record that contains itself, however indirectly, has no encoding:
        // writing one would never finish. This is the one rule the reader of a
        // contract cannot check by eye once there are a few types.
        foreach (var type in contract.Types)
            RequireAcyclic(type, []);

        void RequireAcyclic(ServiceRecord type, List<string> path)
        {
            Require(
                !path.Contains(type.Name, StringComparer.Ordinal),
                $"record {type.Name} contains itself: {string.Join(" -> ", path.Append(type.Name))}");
            path.Add(type.Name);
            foreach (var field in type.Fields)
            {
                // A list of T still contains a T, so the walk goes through it.
                var inner = WireType.Parse(field.Type);
                while (inner is WireType.List list)
                    inner = list.Element;
                if (inner is WireType.Record record && declared.TryGetValue(record.Name, out var next))
                    RequireAcyclic(next, path);
            }
            path.RemoveAt(path.Count - 1);
        }

        foreach (var operation in contract.Operations)
        {
            Require(operation.Op > 0, $"{operation.Name}: operation numbers start at 1");
            Require(operation.Rights.Count > 0, $"{operation.Name}: an operation needs a right");
            Require(
                operation.Rights.All(RightNames.Contains),
                $"{operation.Name}: rights must be invoke, read, or write");
            RequireLayout(operation.Request, $"{operation.Name} request");
            RequireLayout(operation.Response, $"{operation.Name} response");
            // One value is the response contract; use a named record for several fields.
            Require(operation.Response.Count <= 1, $"{operation.Name}: responses carry at most one field; group multiple values in a record");
        }

        void RequireLayout(IReadOnlyList<ServiceField> fields, string what)
        {
            Require(
                fields.Select(static field => field.Name).Distinct(StringComparer.Ordinal).Count()
                    == fields.Count,
                $"{what}: field names must be unique");
            foreach (var field in fields)
            {
                WireType type;
                try
                {
                    type = WireType.Parse(field.Type);
                }
                catch (InvalidDataException error)
                {
                    throw new InvalidDataException($"{contract.Service}: {what}: {error.Message}");
                }
                Require(
                    type.Depth <= MaxTypeDepth,
                    $"{what}: {field.Name} nests {type.Depth} deep; the limit is {MaxTypeDepth}");
                foreach (var named in NamedTypes(type))
                {
                    Require(
                        declared.ContainsKey(named),
                        $"{what}: {field.Name} names the record type {named}, which the contract does not declare");
                }
            }
        }
    }

    // A contract's identity is the hash of its qualified name, so two services
    // that happen to choose the same kind number are still told apart when a
    // client binds (CONTRACT-SERVICE-004). The name is the identity, not the
    // number.
    public static string QualifiedName(ServiceContract contract) => "rill.service." + contract.Service;

    // FNV-1a, 32-bit. Short enough to reimplement by hand in whatever language
    // a host is written in; collisions between two names a person chose are
    // not the threat this guards against, accidental version drift is.
    public static uint ContractId(ServiceContract contract)
    {
        var hash = 2166136261u;
        foreach (var value in Encoding.UTF8.GetBytes(QualifiedName(contract)))
        {
            hash ^= value;
            hash *= 16777619u;
        }
        return hash;
    }

    // Every right a grant for this service may carry: the union of its
    // operations' rights, plus delegate, which any grant may add.
    public static IReadOnlyList<string> RightsDomain(ServiceContract contract) =>
        contract.Operations
            .SelectMany(static operation => operation.Rights)
            .Distinct()
            .OrderBy(static right => right, StringComparer.Ordinal)
            .ToArray();

    // The record type names a type expression mentions, innermost first.
    public static IEnumerable<string> NamedTypes(WireType type)
    {
        switch (type)
        {
            case WireType.Record record:
                yield return record.Name;
                break;
            case WireType.List list:
                foreach (var name in NamedTypes(list.Element))
                    yield return name;
                break;
        }
    }

    // A type is fixed-width when nothing inside it carries its own length, so
    // its size is known from the contract alone and an offset past it is a
    // constant. A record of fixed scalars is itself fixed; a list never is,
    // because its length is the value's and not the type's.
    public static bool IsFixedWidth(WireType type, IReadOnlyDictionary<string, ServiceRecord> types) =>
        type switch
        {
            WireType.Scalar scalar => IsFixed(scalar.Name),
            WireType.Record record => types.TryGetValue(record.Name, out var declared) &&
                declared.Fields.All(field => IsFixedWidth(WireType.Parse(field.Type), types)),
            _ => false
        };

    // The wire width of a fixed-width type. Asking this of anything else is a
    // mistake in the caller, not a contract error.
    public static int WidthOf(WireType type, IReadOnlyDictionary<string, ServiceRecord> types) =>
        type switch
        {
            WireType.Scalar scalar => FixedWidth(scalar.Name),
            WireType.Record record => types[record.Name].Fields
                .Sum(field => WidthOf(WireType.Parse(field.Type), types)),
            _ => throw new InvalidOperationException($"{type} has no fixed width")
        };

    public static IReadOnlyDictionary<string, ServiceRecord> TypeTable(ServiceContract contract) =>
        contract.Types.ToDictionary(static type => type.Name, StringComparer.Ordinal);

    // Scalar fields have a fixed wire width; string and bytes fields carry a
    // four-byte length and then their bytes.
    public static bool IsFixed(string type) => type is "i32" or "i64" or "f32" or "f64";

    public static int FixedWidth(string type) => type is "i64" or "f64" ? 8 : 4;

    public static string Pascal(string name) =>
        string.Concat(char.ToUpperInvariant(name[0]).ToString(), name[1..]);
}
