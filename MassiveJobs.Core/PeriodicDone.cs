using System;
using System.IO;
using System.Text.Json;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The message the job of a periodic job with <see cref="PeriodicJobAttribute.DisableConcurrentExecution"/> sends to
    /// the periodic queue when it has finished: the periodic worker can publish the job again at the next run. The job's
    /// message names the periodic job in a header (<see cref="Worker.PeriodicJobIdHeader"/>).
    /// <para>
    /// The type tag and the body (<c>{"Id":"..."}</c>) are the wire format. An app of a version without this message
    /// drops it as a message of an unknown tag.
    /// </para>
    /// </summary>
    internal static class PeriodicDone
    {
        public const string TypeTag = "massivejobs.periodic.done";

        private static readonly JsonEncodedText IdName = JsonEncodedText.Encode("Id");

        public static RawMessage Create(string periodicJobId)
        {
            using (var stream = new MemoryStream(64))
            {
                using (var writer = new Utf8JsonWriter(stream))
                {
                    writer.WriteStartObject();
                    writer.WriteString(IdName, periodicJobId);
                    writer.WriteEndObject();
                }

                return new RawMessage { TypeTag = TypeTag, Body = stream.ToArray(), IsPersistent = true };
            }
        }

        /// <summary>The periodic job's id, or null if the body isn't a done message's.</summary>
        public static string? ReadId(ReadOnlySpan<byte> body)
        {
            try
            {
                var reader = new Utf8JsonReader(body);
                if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject) return null;

                string? id = null;
                while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
                {
                    var isId = reader.ValueTextEquals("Id");
                    reader.Read();

                    if (isId && reader.TokenType == JsonTokenType.String) id = reader.GetString();
                    else reader.Skip();
                }

                return string.IsNullOrEmpty(id) ? null : id;
            }
            catch (JsonException)
            {
                return null;
            }
        }
    }
}
