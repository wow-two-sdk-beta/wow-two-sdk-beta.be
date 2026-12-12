using System.Text.Json.Serialization;

namespace WoD.Sdk.Beta.Be.Jobs.Core.PersonOperations.Postgres;

/// <summary>Serializes <see cref="PersonOperationRelayEnvelope"/> without reflection: camelCase names, nulls left out.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(PersonOperationRelayEnvelope))]
internal sealed partial class PersonOperationRelayJsonContext : JsonSerializerContext;
