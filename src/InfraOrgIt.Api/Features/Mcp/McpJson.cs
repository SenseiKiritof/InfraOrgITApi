using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace InfraOrgIt.Api.Features.Mcp;

/// <summary>
/// The serializer options for the MCP tool output. The SDK serialises a tool
/// result with these options, so they must match what the tools used to build
/// their JSON strings by hand: web defaults, nulls kept.
///
/// The resolver is mandatory: the SDK marks the options read-only while
/// building the tools and the create path fails without one.
/// </summary>
internal static class McpJson
{
    public static readonly JsonSerializerOptions Options =
        new(JsonSerializerDefaults.Web)
        {
            TypeInfoResolver = new DefaultJsonTypeInfoResolver()
        };
}
