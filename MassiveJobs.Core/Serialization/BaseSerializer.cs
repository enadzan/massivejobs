using System;
using System.Collections.Concurrent;
using System.Reflection;

namespace MassiveJobs.Core.Serialization
{
    /// <summary>
    /// The envelope of a job (the arguments plus scheduling and retry data), for serializers that read and write it
    /// as a <see cref="SerializedEnvelope{TArgs}"/>.
    /// </summary>
    public abstract class BaseSerializer : IJobSerializer
    {
        private static readonly ConcurrentDictionary<Type, EnvelopeInfo> Envelopes = new ConcurrentDictionary<Type, EnvelopeInfo>();

        protected abstract object? DeserializeEnvelope(ReadOnlySpan<byte> data, Type envelopeType);
        protected abstract byte[] SerializeEnvelope(Type argsType, SerializedEnvelope<object> envelope);

        public JobInfo Deserialize(ReadOnlySpan<byte> data, Type jobType, Type argsType)
        {
            if (jobType == null) throw new ArgumentNullException(nameof(jobType));
            if (argsType == null) throw new ArgumentNullException(nameof(argsType));

            var info = Envelopes.GetOrAdd(argsType, CreateEnvelopeInfo);

            var envelope = DeserializeEnvelope(data, info.EnvelopeType) ?? throw new FormatException("The message body is empty");

            var job = info.ToJobInfo(envelope);
            job.JobType = jobType;
            job.ArgsType = argsType;
            return job;
        }

        public byte[] Serialize(JobInfo jobInfo)
        {
            var envelope = new SerializedEnvelope<object>
            {
                A = jobInfo.Args,
                At = jobInfo.RunAtUtc,
                R = jobInfo.Retries,
                E = jobInfo.Err,
                T = jobInfo.TimeoutMs,
                G = jobInfo.GroupKey,
                P = jobInfo.PeriodicRunInfo
            };

            return SerializeEnvelope(jobInfo.ArgsType, envelope);
        }

        private static EnvelopeInfo CreateEnvelopeInfo(Type argsType)
        {
            var method = typeof(BaseSerializer)
                .GetMethod(nameof(ToJobInfo), BindingFlags.Static | BindingFlags.NonPublic)!
                .MakeGenericMethod(argsType);

            var toJobInfo = (Func<object, JobInfo>)method.CreateDelegate(typeof(Func<object, JobInfo>));

            return new EnvelopeInfo(typeof(SerializedEnvelope<>).MakeGenericType(argsType), toJobInfo);
        }

        private static JobInfo ToJobInfo<TArgs>(object envelope)
        {
            var serialized = (SerializedEnvelope<TArgs>)envelope;

            return new JobInfo
            {
                Args = serialized.A,
                RunAtUtc = serialized.At,
                Retries = serialized.R,
                Err = serialized.E,
                TimeoutMs = serialized.T,
                GroupKey = serialized.G,
                PeriodicRunInfo = serialized.P
            };
        }

        private sealed class EnvelopeInfo
        {
            public EnvelopeInfo(Type envelopeType, Func<object, JobInfo> toJobInfo)
            {
                EnvelopeType = envelopeType;
                ToJobInfo = toJobInfo;
            }

            public Type EnvelopeType { get; }
            public Func<object, JobInfo> ToJobInfo { get; }
        }

        /// <summary>
        /// The serialized shape of a job. The property names and their order are the wire format: change them only on
        /// purpose, with new fixtures (MassiveJobs.Core.Tests/WireFormat).
        /// </summary>
        protected class SerializedEnvelope<TArgs>
        {
            public TArgs? A { get; set; }
            public DateTime? At { get; set; }
            public int? R { get; set; }
            public string? E { get; set; }
            public int? T { get; set; }
            public string? G { get; set; }
            public PeriodicRunInfo? P { get; set; }
        }
    }
}
