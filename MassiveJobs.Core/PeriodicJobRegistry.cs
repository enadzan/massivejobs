using System;
using System.Collections.Generic;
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

        public PeriodicJobRegistry(IEnumerable<PeriodicJobDefinition> definitions, IJobSerializer serializer, IJobTypeProvider typeProvider)
        {
            _entries = new Dictionary<string, Entry>(StringComparer.Ordinal);

            foreach (var definition in definitions)
            {
                if (_entries.ContainsKey(definition.Id))
                {
                    throw new InvalidOperationException($"Periodic job id '{definition.Id}' is defined more than once");
                }

                _entries.Add(definition.Id, new Entry(definition, ComputeVersion(definition, serializer, typeProvider)));
            }
        }

        public IReadOnlyCollection<Entry> Entries => _entries.Values;

        public bool TryGet(string id, out Entry entry) => _entries.TryGetValue(id, out entry);

        /// <summary>
        /// A hash of everything that makes the definition: the job, its arguments as serialized, the schedule and the timeout.
        /// The same on every app with the same definition.
        /// </summary>
        private static string ComputeVersion(PeriodicJobDefinition definition, IJobSerializer serializer, IJobTypeProvider typeProvider)
        {
            var template = new JobInfo
            {
                JobType = definition.JobType,
                ArgsType = definition.ArgsType,
                Args = definition.Args,
                TimeoutMs = definition.TimeoutMs
            };

            var body = serializer.Serialize(template, typeProvider);
            var text = typeProvider.TypeToTag(definition.ArgsType) + "\n" + definition.Schedule + "\n";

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
            public JobInfo CreateRunMessage(DateTime runTimeUtc)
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
                        NextRunTime = runTimeUtc,
                        Version = Version,
                        RepeatSeconds = schedule.IntervalSeconds,
                        CronExp = schedule.CronExpression,
                        TzId = schedule.TimeZoneId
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
                    TimeoutMs = Definition.TimeoutMs
                };
            }
        }
    }
}
