using System.Globalization;
using System.Text;

namespace Caldril.ServiceGen;

// The C++ constants a host implementing a reserved service builds against:
// operation numbers, error codes, the rights each operation admits, and each
// contract's identity and rights domain. The machine keeps no admission table
// of its own any more, so this header is what lets
// rill_service_register bind a host to the contract its clients were
// generated from.
public static class HeaderEmitter
{
    public const string DefaultPath = "vm/include/caldril/services.h";

    private static readonly Dictionary<string, string> rightConstants =
        new(StringComparer.Ordinal)
        {
            ["invoke"] = "kRightInvoke",
            ["read"] = "kRightRead",
            ["write"] = "kRightWrite",
        };

    public static string Render(IReadOnlyList<ServiceContract> contracts)
    {
        var text = new StringBuilder();
        text.Append("""
            // World-service protocol constants.
            //
            // Generated from caldril-contracts/services/*.json by Caldril.ServiceGen
            // (the ServiceContractTests golden test runs it; set
            // RILL_UPDATE_GENERATED=1 to rewrite). Do not edit.
            //
            // Wire layout: request and response fields appear in contract order and
            // are decoded in sequence; an i32 is four little-endian bytes and an i64
            // eight, an f32 is its four IEEE 754 binary32 bytes and an f64 its eight
            // binary64 bytes, all little-endian, and a string (UTF-8) or bytes field
            // carries a four-byte little-endian length and then that many bytes. A
            // decoder ignores trailing bytes. Under the same contract identity, fields
            // may be appended only to the top-level response of an existing operation.
            // Its request shape and all embedded record shapes are frozen.

            #pragma once
            #include <cstdint>

            namespace caldril::services {

            inline constexpr uint32_t kRightDelegate = 1u << 2;
            inline constexpr uint32_t kRightInvoke = 1u << 4;
            inline constexpr uint32_t kRightRead = 1u << 5;
            inline constexpr uint32_t kRightWrite = 1u << 6;

            """);
        foreach (var contract in contracts)
        {
            text.Append('\n');
            text.Append(CultureInfo.InvariantCulture, $"namespace {contract.Service} {{\n");
            text.Append(CultureInfo.InvariantCulture, $"inline constexpr uint8_t kKind = {contract.Kind};\n");
            text.Append(CultureInfo.InvariantCulture, $"inline constexpr uint32_t kVersion = {contract.Version};\n");
            text.Append("enum class Op : uint32_t {\n");
            foreach (var operation in contract.Operations)
            {
                text.Append(CultureInfo.InvariantCulture,
                    $"  {ServiceContracts.Pascal(operation.Name)} = {operation.Op},\n");
            }
            text.Append("};\n");
            text.Append("enum class Error : int32_t {\n");
            foreach (var error in contract.Errors)
                text.Append(CultureInfo.InvariantCulture, $"  {error.Name} = {error.Code},\n");
            text.Append("};\n");
            text.Append(CultureInfo.InvariantCulture, $"}}  // namespace {contract.Service}\n");
        }

        text.Append("""

            // Admission table: the binding must hold at least one of anyOfRights.
            // Other fibers run while a request to an operation that `waits` is
            // parked; any other holds its fiber's turn (VM-FIBER-013).
            struct OperationContract {
              uint8_t kind;
              uint32_t op;
              uint32_t anyOfRights;
              bool waits;
            };

            inline constexpr OperationContract kOperations[] = {

            """);
        foreach (var contract in contracts)
        {
            foreach (var operation in contract.Operations)
            {
                var rights = string.Join(" | ", operation.Rights.Select(right => rightConstants[right]));
                text.Append(CultureInfo.InvariantCulture,
                    $"  {{{contract.Kind}, {operation.Op}, {rights}, {(operation.Waits ? "true" : "false")}}},  // {contract.Service}.{operation.Name}\n");
            }
        }
        text.Append("""
            };

            // What each service promises, as a host registers it: the identity a
            // client binds against, and every right a grant for it may carry.
            struct ServiceContractInfo {
              uint8_t kind;
              uint32_t contractId;
              uint32_t version;
              uint32_t rightsDomain;
            };

            inline constexpr ServiceContractInfo kContracts[] = {

            """);
        foreach (var contract in contracts)
        {
            var domain = string.Join(
                " | ",
                ServiceContracts.RightsDomain(contract)
                    .Select(right => rightConstants[right])
                    .Append("kRightDelegate"));
            text.Append(CultureInfo.InvariantCulture,
                $"  {{{contract.Kind}, {ServiceContracts.ContractId(contract)}u, {contract.Version}u, " +
                $"{domain}}},  // {ServiceContracts.QualifiedName(contract)}\n");
        }
        text.Append("""
            };

            }  // namespace caldril::services

            """);
        // Raw literals take the line endings of this file's checkout.
        return text.ToString().ReplaceLineEndings("\n");
    }
}
