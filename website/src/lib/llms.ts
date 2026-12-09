import { getCollection, type CollectionEntry } from 'astro:content';
import { SITE_URL, GITHUB_URL } from '../../site.config.mjs';
import { docSlugs } from '../sidebar.mjs';

type Doc = CollectionEntry<'docs'>;

export const pageUrl = (slug: string) => new URL(`${slug}/`, SITE_URL).href;

/** The docs pages, in the sidebar's order. */
export async function getDocs(): Promise<Doc[]> {
  const docs = await getCollection('docs');
  const bySlug = new Map(docs.map((doc) => [doc.id, doc]));

  return docSlugs.map((slug) => {
    const doc = bySlug.get(slug);
    if (!doc) throw new Error(`The sidebar has ${slug}, but there's no such page`);
    return doc;
  });
}

/** A page's source as plain markdown: without the MDX imports and components (a tab becomes a bold label), with absolute links. */
export function toPlainMarkdown(doc: Doc): string {
  const base = new URL(`${doc.id}/`, SITE_URL);

  return (doc.body ?? '')
    .replace(/^import .*$/gm, '')
    .replace(/^[ \t]*<\/?(Tabs|Steps)\b[^>\n]*>[ \t]*$/gm, '')
    .replace(/^[ \t]*<TabItem label="([^"]+)">[ \t]*$/gm, '**$1**')
    .replace(/^[ \t]*<\/TabItem>[ \t]*$/gm, '')
    .replace(/\]\((\.\.\/[^)]*)\)/g, (_, href: string) => `](${new URL(href, base).href})`)
    .replace(/\n{3,}/g, '\n\n')
    .trim();
}

export const intro = `# MassiveJobs

> Distributed background jobs for .NET on RabbitMQ 4.4+ or Redis 8.8+. Apps publish jobs (immediate, scheduled, long-running) as messages; workers in any number of apps run them, and the application's database isn't involved. Scheduled jobs and retries wait in the broker (RabbitMQ: delayed delivery in quorum queues; Redis: a delayed stream and a sorted set), periodic jobs are defined with attributes in code, failed jobs end in a failed queue that IFailedJobs inspects and requeues. Targets .NET 10, .NET 11 and netstandard2.0 (.NET Framework 4.6.2+), trimming and Native AOT compatible.

These docs describe MassiveJobs 1.4 (on NuGet: MassiveJobs.Core, MassiveJobs.RabbitMqBroker, MassiveJobs.RedisBroker). Versions before 1.0 (0.45.1 and older) have a different API. Source: ${GITHUB_URL}`;

export const textResponse = (text: string) =>
  new Response(text + '\n', { headers: { 'Content-Type': 'text/plain; charset=utf-8' } });
