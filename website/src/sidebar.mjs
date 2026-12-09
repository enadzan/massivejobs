// The docs' sidebar, also the order of the pages in /llms.txt and /llms-full.txt.
export const sidebar = [
  {
    label: 'Start here',
    items: [
      { label: 'Getting started', slug: 'docs/getting-started' },
      { label: 'Jobs', slug: 'docs/jobs' },
      { label: 'Guarantees', slug: 'docs/guarantees' },
    ],
  },
  {
    label: 'Guides',
    items: [
      { label: 'Scheduling', slug: 'docs/scheduling' },
      { label: 'Periodic jobs', slug: 'docs/periodic-jobs' },
      { label: 'Continuations', slug: 'docs/continuations' },
      { label: 'Failures, retries and stopping', slug: 'docs/failures-and-retries' },
      { label: 'Queues and workers', slug: 'docs/queues-and-workers' },
      { label: 'Metrics, traces and health', slug: 'docs/observability' },
      { label: 'Testing', slug: 'docs/testing' },
      { label: 'Trimming and Native AOT', slug: 'docs/trimming-and-aot' },
      { label: 'Using MassiveJobs with AI agents', slug: 'docs/ai-agents' },
    ],
  },
  {
    label: 'Reference',
    items: [
      { label: 'Configuration', slug: 'docs/configuration' },
      { label: 'RabbitMQ', slug: 'docs/rabbitmq' },
      { label: 'Redis', slug: 'docs/redis' },
      { label: 'Moving to another broker', slug: 'docs/moving-to-another-broker' },
      { label: 'Throughput and benchmarks', slug: 'docs/throughput' },
      { label: 'Upgrading from 0.45', slug: 'docs/upgrading' },
    ],
  },
];

export const docSlugs = sidebar.flatMap((group) => group.items.map((item) => item.slug));
