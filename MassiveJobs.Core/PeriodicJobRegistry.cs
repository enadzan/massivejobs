using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace MassiveJobs.Core
{
    /// <summary>
    /// The periodic jobs defined in this app, by id, each with the version of its definition.
    /// </summary>
    internal sealed class PeriodicJobRegistry
    {
        private readonly Dictionary<string, Entry> _entries;

        /// <param name="definitions">Definitions besides those of the registered jobs' attributes (tests).</param>
        public PeriodicJobRegistry(IEnumerable<PeriodicJobDefinition> definitions, IJobSerializer serializer, JobRegistry jobs)
        {
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

            foreach (var definition in definitions.Concat(jobs.Registrations.SelectMany(r => r.PeriodicJobs)))
            {
                if (_entries.ContainsKey(definition.Id))
                {
                    throw new InvalidOperationException($"Periodic job id '{definition.Id}' is defined more than once");
                }

                _entries.Add(definition.Id, new Entry(definition, ComputeVersion(definition, serializer, jobs)));
            }
        }

        public IReadOnlyCollection<Entry> Entries => _entries.Values;

        public bool TryGet(string id, [NotNullWhen(true)] out Entry? entry) => _entries.TryGetValue(id, out entry);

        /// <summary>
        /// A hash of everything that makes the definition: the job's tag, its arguments as serialized, the schedule, the timeout,
        /// and <see cref="PeriodicJobDefinition.DisableConcurrentExecution"/> (only when it's set: the versions of 1.0's
        /// definitions stay the same). The same on every app with the same definition.
        /// </summary>
        private static string ComputeVersion(PeriodicJobDefinition definition, IJobSerializer serializer, JobRegistry jobs)
        {
            var template = new JobInfo
            {
                JobType = definition.JobType,
                ArgsType = definition.ArgsType,
                Args = definition.Args,
                TimeoutMs = definition.TimeoutMs
            };

            var body = serializer.Serialize(template);
            var text = jobs.GetRegistration(template).Tag + "\n" + definition.Schedule + "\n";
            if (definition.DisableConcurrentExecution) text += "no concurrent execution\n";

            using (var sha = SHA256.Create())
            {
                var textBytes = Encoding.UTF8.GetBytes(text);
                var hash = sha.ComputeHash(textBytes.Concat(body).ToArray());
                return BitConverter.ToString(hash, 0, 8).Replace("-", "").ToLowerInvariant();
            }
        }

        internal sealed class Entry
        {
            public Entry(PeriodicJobDefinition definition, string version)
            {
                Definition = definition;
                Version = version;
            }

            public PeriodicJobDefinition Definition { get; }
            public string Version { get; }

            /// <summary>
            /// The run at <paramref name="runTimeUtc"/>, as the message that waits in the periodic queue until then.
            /// </summary>
            /// <param name="inFlightUntilUtc">See <see cref="PeriodicRunInfo.InFlightUntilUtc"/>.</param>
            public JobInfo CreateRunMessage(DateTime runTimeUtc, DateTime? inFlightUntilUtc = null)
            {
                var schedule = Definition.Schedule;

                return new JobInfo
                {
                    JobType = Definition.JobType,
                    ArgsType = Definition.ArgsType,
                    Args = Definition.Args,
                    TimeoutMs = Definition.TimeoutMs,
                    GroupKey = Definition.Id,
                    RunAtUtc = runTimeUtc,
                    PeriodicRunInfo = new PeriodicRunInfo
                    {
                        RunTimeUtc = runTimeUtc,
                        Version = Version,
                        IntervalSeconds = schedule.IntervalSeconds,
                        CronExpression = schedule.CronExpression,
                        TimeZoneId = schedule.TimeZoneId,
                        InFlightUntilUtc = inFlightUntilUtc
                    }
                };
            }

            /// <summary>
            /// The job itself, as the run publishes it to an immediate or long-running queue.
            /// </summary>
            public JobInfo CreateJob()
            {
                return new JobInfo
                {
                    JobType = Definition.JobType,
                    ArgsType = Definition.ArgsType,
                    Args = Definition.Args,
                    TimeoutMs = Definition.TimeoutMs,
                    PeriodicJobId = Definition.DisableConcurrentExecution ? Definition.Id : null
                };
            }
        }
    }
}
