using System;
using System.IO;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

namespace MassiveJobs.Core.Serialization
{
    /// <summary>
    /// Jobs as JSON: an envelope with the job's arguments (<c>A</c>), its scheduling and retry data (<c>At</c>, <c>R</c>,
    /// <c>E</c>, <c>T</c>, <c>G</c>, <c>P</c>) and its continuations (<c>C</c>: <c>[{"W":when,"J":tag,"D":delay ms,"B":envelope}]</c>, <c>D</c> only when set);
    /// null ones left out. The property names and their order are the wire format: change them only on purpose, with
    /// new fixtures (MassiveJobs.Core.Tests/WireFormat).
    /// <para>
    /// The envelope is written and read here, without reflection. The arguments go through System.Text.Json with the
    /// metadata of <see cref="MassiveJobsOptions.JsonTypeInfoResolver"/>, e.g. a <c>JsonSerializerContext</c> that lists the
    /// arguments types (needed under Native AOT); without one, through reflection. Strings and the other primitive
    /// types need no metadata.
    /// </para>
    /// </summary>
    public sealed class DefaultSerializer : IJobSerializer
    {
        // The envelope's property names, encoded once.
        private static readonly JsonEncodedText ArgsName = JsonEncodedText.Encode("A");
        private static readonly JsonEncodedText RunAtName = JsonEncodedText.Encode("At");
        private static readonly JsonEncodedText RetriesName = JsonEncodedText.Encode("R");
        private static readonly JsonEncodedText ErrName = JsonEncodedText.Encode("E");
        private static readonly JsonEncodedText TimeoutName = JsonEncodedText.Encode("T");
        private static readonly JsonEncodedText GroupKeyName = JsonEncodedText.Encode("G");
        private static readonly JsonEncodedText PeriodicName = JsonEncodedText.Encode("P");
        private static readonly JsonEncodedText RunTimeUtcName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.RunTimeUtc));
        private static readonly JsonEncodedText VersionName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.Version));
        private static readonly JsonEncodedText IntervalSecondsName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.IntervalSeconds));
        private static readonly JsonEncodedText CronExpressionName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.CronExpression));
        private static readonly JsonEncodedText TimeZoneIdName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.TimeZoneId));
        private static readonly JsonEncodedText InFlightUntilUtcName = JsonEncodedText.Encode(nameof(PeriodicRunInfo.InFlightUntilUtc));
        private static readonly JsonEncodedText ContinuationsName = JsonEncodedText.Encode("C");
        private static readonly JsonEncodedText WhenName = JsonEncodedText.Encode("W");
        private static readonly JsonEncodedText JobTagName = JsonEncodedText.Encode("J");
        private static readonly JsonEncodedText DelayName = JsonEncodedText.Encode("D");
        private static readonly JsonEncodedText BodyName = JsonEncodedText.Encode("B");

        private const int MaxKeptBufferSize = 64 * 1024;

        // No MassiveJobs version writes a longer delay (JobInfo.ContinueWith refuses it).
        private static readonly long MaxContinuationDelayMs = (long)JobInfo.MaxContinuationDelay.TotalMilliseconds;

        [ThreadStatic]
        private static WriteBuffer? _threadBuffer;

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

            // The thread's writer and buffer, reused. Taken while in use, so a serialization nested in this one (from
            // an argument's converter) gets its own.
            var buffer = _threadBuffer ?? new WriteBuffer();
            _threadBuffer = null;

            try
            {
                buffer.Stream.SetLength(0);
                buffer.Writer.Reset(buffer.Stream);

                Write(buffer.Writer, jobInfo);

                buffer.Writer.Flush();
                return buffer.Stream.ToArray();
            }
            finally
            {
                // Don't keep a buffer an unusually large message grew.
                if (buffer.Stream.Capacity <= MaxKeptBufferSize) _threadBuffer = buffer;
            }
        }

        private void Write(Utf8JsonWriter writer, JobInfo jobInfo)
        {
            writer.WriteStartObject();

            if (jobInfo.Args != null)
            {
                writer.WritePropertyName(ArgsName);
                JsonSerializer.Serialize(writer, jobInfo.Args, GetTypeInfo(jobInfo.ArgsType));
            }

            if (jobInfo.RunAtUtc.HasValue) writer.WriteString(RunAtName, jobInfo.RunAtUtc.Value);
            if (jobInfo.Retries.HasValue) writer.WriteNumber(RetriesName, jobInfo.Retries.Value);
            if (jobInfo.Err != null) writer.WriteString(ErrName, jobInfo.Err);
            if (jobInfo.TimeoutMs.HasValue) writer.WriteNumber(TimeoutName, jobInfo.TimeoutMs.Value);
            if (jobInfo.GroupKey != null) writer.WriteString(GroupKeyName, jobInfo.GroupKey);

            if (jobInfo.PeriodicRunInfo is PeriodicRunInfo run)
            {
                writer.WriteStartObject(PeriodicName);
                writer.WriteString(RunTimeUtcName, run.RunTimeUtc);
                if (run.Version != null) writer.WriteString(VersionName, run.Version);
                writer.WriteNumber(IntervalSecondsName, run.IntervalSeconds);
                if (run.CronExpression != null) writer.WriteString(CronExpressionName, run.CronExpression);
                if (run.TimeZoneId != null) writer.WriteString(TimeZoneIdName, run.TimeZoneId);
                if (run.InFlightUntilUtc.HasValue) writer.WriteString(InFlightUntilUtcName, run.InFlightUntilUtc.Value);
                writer.WriteEndObject();
            }

            if (jobInfo.Continuations is List<JobContinuationEntry> continuations && continuations.Count > 0)
            {
                writer.WriteStartArray(ContinuationsName);
                foreach (var continuation in continuations)
                {
                    // The publisher has turned each continuation into its tag and envelope (DefaultJobPublisher).
                    if (continuation.Tag == null || continuation.Body == null)
                    {
                        throw new InvalidOperationException("A continuation of the job wasn't prepared by the publisher");
                    }

                    writer.WriteStartObject();
                    writer.WriteNumber(WhenName, (int)continuation.When);
                    writer.WriteString(JobTagName, continuation.Tag);
                    if (continuation.Delay is TimeSpan delay) writer.WriteNumber(DelayName, (long)delay.TotalMilliseconds);
                    writer.WritePropertyName(BodyName);
                    writer.WriteRawValue(continuation.Body, skipInputValidation: true);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }

            writer.WriteEndObject();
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
                    case "C":
                        job.Continuations = ReadContinuations(ref reader, data);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return job;
        }

        /// <summary>
        /// The timeout and the continuations of a job's envelope, read without its arguments' types: for a message whose
        /// job this app can't read (an unknown tag, a corrupt argument), and for continuations, which are published as
        /// they are. Throws a <see cref="JsonException"/> if the body isn't an envelope.
        /// </summary>
        internal static (int? TimeoutMs, List<JobContinuationEntry>? Continuations) ReadEnvelope(ReadOnlySpan<byte> data)
        {
            var reader = new Utf8JsonReader(data);
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) throw new JsonException("The message body isn't a JSON object");

            int? timeoutMs = null;
            List<JobContinuationEntry>? continuations = null;

            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var name = reader.GetString();
                reader.Read();

                switch (name)
                {
                    case "T":
                        timeoutMs = reader.TokenType == JsonTokenType.Null ? (int?)null : reader.GetInt32();
                        break;
                    case "C":
                        continuations = ReadContinuations(ref reader, data);
                        break;
                    default:
                        reader.Skip();
                        break;
                }
            }

            return (timeoutMs, continuations);
        }

        /// <summary>The envelope without its continuations (<c>C</c>): a job requeued from the failed queue starts over without them.</summary>
        internal static byte[] RemoveContinuations(byte[] data)
        {
            try
            {
                using (var document = JsonDocument.Parse(data))
                {
                    var root = document.RootElement;
                    if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("C", out _)) return data;

                    using (var stream = new MemoryStream(data.Length))
                    {
                        using (var writer = new Utf8JsonWriter(stream))
                        {
                            writer.WriteStartObject();
                            foreach (var property in root.EnumerateObject())
                            {
                                if (property.NameEquals("C")) continue;
                                property.WriteTo(writer);
                            }
                            writer.WriteEndObject();
                        }

                        return stream.ToArray();
                    }
                }
            }
            catch (JsonException)
            {
                return data;
            }
        }

        private static List<JobContinuationEntry>? ReadContinuations(ref Utf8JsonReader reader, ReadOnlySpan<byte> data)
        {
            if (reader.TokenType == JsonTokenType.Null) return null;
            if (reader.TokenType != JsonTokenType.StartArray) throw new JsonException("C isn't a JSON array");

            var continuations = new List<JobContinuationEntry>();

            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
            {
                if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("A continuation isn't a JSON object");

                var continuation = new JobContinuationEntry();

                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var name = reader.GetString();
                    reader.Read();

                    switch (name)
                    {
                        case "W":
                            continuation.When = (JobContinuation)reader.GetInt32();
                            break;
                        case "J":
                            continuation.Tag = reader.GetString();
                            break;
                        case "D":
                            var delayMs = reader.TokenType == JsonTokenType.Null ? 0 : reader.GetInt64();
                            if (delayMs < 0 || delayMs > MaxContinuationDelayMs) throw new JsonException($"A continuation's delay is out of range ({delayMs} ms)");
                            continuation.Delay = delayMs > 0 ? TimeSpan.FromMilliseconds(delayMs) : (TimeSpan?)null;
                            break;
                        case "B":
                            if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("A continuation's body isn't a JSON object");

                            // The envelope's bytes, as they are: the continuation is published unchanged.
                            var start = checked((int)reader.TokenStartIndex);
                            reader.Skip();
                            continuation.Body = data.Slice(start, checked((int)reader.BytesConsumed) - start).ToArray();
                            break;
                        default:
                            reader.Skip();
                            break;
                    }
                }

                if (string.IsNullOrEmpty(continuation.Tag) || continuation.Body == null) throw new JsonException("A continuation has no job tag or body");
                continuations.Add(continuation);
            }

            return continuations.Count > 0 ? continuations : null;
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
                    case nameof(PeriodicRunInfo.InFlightUntilUtc):
                        run.InFlightUntilUtc = reader.TokenType == JsonTokenType.Null ? (DateTime?)null : reader.GetDateTime();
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

        private sealed class WriteBuffer
        {
            public WriteBuffer()
            {
                Stream = new MemoryStream(256);
                Writer = new Utf8JsonWriter(Stream);
            }

            public MemoryStream Stream { get; }

            public Utf8JsonWriter Writer { get; }
        }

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
