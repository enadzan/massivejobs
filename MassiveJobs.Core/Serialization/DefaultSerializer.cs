using System;
using System.IO;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MassiveJobs.Core.Serialization
{
    /// <summary>
    /// Jobs as JSON: an envelope with the job's arguments (<c>A</c>) and its scheduling and retry data (<c>At</c>, <c>R</c>,
    /// <c>E</c>, <c>T</c>, <c>G</c>, <c>P</c>; null ones left out). The property names and their order are the wire
    /// format: change them only on purpose, with new fixtures (MassiveJobs.Core.Tests/WireFormat).
    /// <para>
    /// The envelope is written and read here, without reflection. The arguments go through System.Text.Json with the
    /// metadata of <see cref="MassiveJobsOptions.JsonTypeInfoResolver"/>, e.g. a <c>JsonSerializerContext</c> that lists the
    /// arguments types (needed under Native AOT); without one, through reflection. Strings and the other primitive
    /// types need no metadata.
    /// </para>
    /// </summary>
    public sealed class DefaultSerializer : IJobSerializer
    {
        private readonly JsonSerializerOptions _options;
        private readonly ConcurrentDictionary<Type, JsonTypeInfo> _typeInfos = new ConcurrentDictionary<Type, JsonTypeInfo>();

        /// <param name="resolver">The metadata of the arguments types; by default System.Text.Json's reflection-based one.</param>
        public DefaultSerializer(IJsonTypeInfoResolver? resolver = null)
        {
            _options = new JsonSerializerOptions
            {
                DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
                IgnoreReadOnlyProperties = true,
                TypeInfoResolver = JsonTypeInfoResolver.Combine(PrimitivesResolver.Instance, resolver ?? CreateReflectionResolver())
            };
        }

        public byte[] Serialize(JobInfo jobInfo)
        {
            if (jobInfo == null) throw new ArgumentNullException(nameof(jobInfo));

            var buffer = new MemoryStream(256);
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();

                if (jobInfo.Args != null)
                {
                    writer.WritePropertyName("A");
                    JsonSerializer.Serialize(writer, jobInfo.Args, GetTypeInfo(jobInfo.ArgsType));
                }

                if (jobInfo.RunAtUtc.HasValue) writer.WriteString("At", jobInfo.RunAtUtc.Value);
                if (jobInfo.Retries.HasValue) writer.WriteNumber("R", jobInfo.Retries.Value);
                if (jobInfo.Err != null) writer.WriteString("E", jobInfo.Err);
                if (jobInfo.TimeoutMs.HasValue) writer.WriteNumber("T", jobInfo.TimeoutMs.Value);
                if (jobInfo.GroupKey != null) writer.WriteString("G", jobInfo.GroupKey);

                if (jobInfo.PeriodicRunInfo is PeriodicRunInfo run)
                {
                    writer.WriteStartObject("P");
                    writer.WriteString(nameof(PeriodicRunInfo.RunTimeUtc), run.RunTimeUtc);
                    if (run.Version != null) writer.WriteString(nameof(PeriodicRunInfo.Version), run.Version);
                    writer.WriteNumber(nameof(PeriodicRunInfo.IntervalSeconds), run.IntervalSeconds);
                    if (run.CronExpression != null) writer.WriteString(nameof(PeriodicRunInfo.CronExpression), run.CronExpression);
                    if (run.TimeZoneId != null) writer.WriteString(nameof(PeriodicRunInfo.TimeZoneId), run.TimeZoneId);
                    writer.WriteEndObject();
                }

                writer.WriteEndObject();
            }

            return buffer.ToArray();
        }

        public JobInfo Deserialize(ReadOnlySpan<byte> data, Type jobType, Type argsType)
        {
            if (jobType == null) throw new ArgumentNullException(nameof(jobType));
            if (argsType == null) throw new ArgumentNullException(nameof(argsType));

            var job = new JobInfo { JobType = jobType, ArgsType = argsType };
            var reader = new Utf8JsonReader(data);

            if (!reader.Read() || reader.TokenType == JsonTokenType.Null) throw new FormatException("The message body is empty");
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("The message body isn't a JSON object");

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString();
                reader.Read();

                switch (name)
                {
                    case "A":
                        job.Args = argsType == typeof(VoidArgs) ? SkipValue(ref reader) : JsonSerializer.Deserialize(ref reader, GetTypeInfo(argsType));
                        break;
                    case "At":
                        job.RunAtUtc = reader.TokenType == JsonTokenType.Null ? (DateTime?)null : reader.GetDateTime();
                        break;
                    case "R":
                        job.Retries = reader.TokenType == JsonTokenType.Null ? (int?)null : reader.GetInt32();
                        break;
                    case "E":
                        job.Err = reader.GetString();
                        break;
                    case "T":
                        job.TimeoutMs = reader.TokenType == JsonTokenType.Null ? (int?)null : reader.GetInt32();
                        break;
                    case "G":
                        job.GroupKey = reader.GetString();
                        break;
                    case "P":
                        job.PeriodicRunInfo = ReadPeriodicRunInfo(ref reader);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return job;
        }

        /// <summary>
        /// Throws if the arguments of <paramref name="argsType"/> have no metadata, e.g. under Native AOT without a
        /// <see cref="MassiveJobsOptions.JsonTypeInfoResolver"/> that lists them. Called for every registered job at start.
        /// </summary>
        internal void CheckArgsType(Type argsType)
        {
            if (argsType == typeof(VoidArgs)) return;

            try
            {
                GetTypeInfo(argsType);
            }
            catch (Exception ex) when (ex is NotSupportedException || ex is InvalidOperationException)
            {
                throw new InvalidOperationException(
                    $"Job arguments of type {argsType} can't be serialized: {ex.Message} Add the type to the JsonSerializerContext " +
                    "of MassiveJobsOptions.JsonTypeInfoResolver ([JsonSerializable(typeof(...))]).", ex);
            }
        }

        private JsonTypeInfo GetTypeInfo(Type type) => _typeInfos.GetOrAdd(type, t => _options.GetTypeInfo(t));

        private static object? SkipValue(ref Utf8JsonReader reader)
        {
            reader.Skip();
            return null;
        }

        private static PeriodicRunInfo? ReadPeriodicRunInfo(ref Utf8JsonReader reader)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("P isn't a JSON object");

            var run = new PeriodicRunInfo();

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString();
                reader.Read();

                switch (name)
                {
                    case nameof(PeriodicRunInfo.RunTimeUtc):
                        run.RunTimeUtc = reader.GetDateTime();
                        break;
                    case nameof(PeriodicRunInfo.Version):
                        run.Version = reader.GetString()!;
                        break;
                    case nameof(PeriodicRunInfo.IntervalSeconds):
                        run.IntervalSeconds = reader.GetInt32();
                        break;
                    case nameof(PeriodicRunInfo.CronExpression):
                        run.CronExpression = reader.GetString();
                        break;
                    case nameof(PeriodicRunInfo.TimeZoneId):
                        run.TimeZoneId = reader.GetString();
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return run;
        }

        // Under trimming and Native AOT the SDK turns reflection off (JsonSerializerIsReflectionEnabledByDefault=false);
        // then an app without a resolver gets one that knows only the primitives, and CheckArgsType names what's missing.
        [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "Only when JsonSerializer.IsReflectionEnabledByDefault")]
        [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "Only when JsonSerializer.IsReflectionEnabledByDefault")]
        private static IJsonTypeInfoResolver CreateReflectionResolver()
            => JsonSerializer.IsReflectionEnabledByDefault ? new DefaultJsonTypeInfoResolver() : (IJsonTypeInfoResolver)PrimitivesResolver.Instance;

        /// <summary>The primitive types (and string) as arguments: System.Text.Json's own converters, no reflection.</summary>
        private sealed class PrimitivesResolver : IJsonTypeInfoResolver
        {
            public static readonly PrimitivesResolver Instance = new PrimitivesResolver();

            public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options)
            {
                if (type == typeof(string)) return JsonMetadataServices.CreateValueInfo<string>(options, JsonMetadataServices.StringConverter);
                if (type == typeof(int)) return JsonMetadataServices.CreateValueInfo<int>(options, JsonMetadataServices.Int32Converter);
                if (type == typeof(long)) return JsonMetadataServices.CreateValueInfo<long>(options, JsonMetadataServices.Int64Converter);
                if (type == typeof(bool)) return JsonMetadataServices.CreateValueInfo<bool>(options, JsonMetadataServices.BooleanConverter);
                if (type == typeof(double)) return JsonMetadataServices.CreateValueInfo<double>(options, JsonMetadataServices.DoubleConverter);
                if (type == typeof(decimal)) return JsonMetadataServices.CreateValueInfo<decimal>(options, JsonMetadataServices.DecimalConverter);
                if (type == typeof(Guid)) return JsonMetadataServices.CreateValueInfo<Guid>(options, JsonMetadataServices.GuidConverter);
                if (type == typeof(DateTime)) return JsonMetadataServices.CreateValueInfo<DateTime>(options, JsonMetadataServices.DateTimeConverter);
                if (type == typeof(DateTimeOffset)) return JsonMetadataServices.CreateValueInfo<DateTimeOffset>(options, JsonMetadataServices.DateTimeOffsetConverter);
                return null;
            }
        }
    }
}
