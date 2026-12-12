---
title: Using MassiveJobs with AI agents
description: The MassiveJobs agent skill and the llms.txt and llms-full.txt files of these docs, for coding assistants and agents that write code with MassiveJobs.
---

Coding assistants know MassiveJobs from its older releases, whose API is different. Give them the current API.

## The agent skill

MassiveJobs has an [agent skill](https://github.com/enadzan/massivejobs/tree/master/skills/massivejobs): instructions an
assistant loads when it works with MassiveJobs. It covers the jobs, registering and publishing them, periodic jobs, retries,
continuations and tests. Install it into your project with the [skills](https://skills.sh) tool, which supports Claude
Code, Codex, Cursor and many others:

```bash
npx skills add enadzan/massivejobs
```

## The docs as markdown

For assistants that don't take skills, or for anything the skill doesn't cover:

- [`/llms.txt`](/llms.txt): an index of these pages, with a line on each.
- [`/llms-full.txt`](/llms-full.txt): every page as plain markdown, in one file. Give it to an agent as context, or put
  it in your repository's agent instructions as a link.

A line like this in your `AGENTS.md` or `CLAUDE.md` is usually enough:

```markdown
Background jobs use MassiveJobs 1.4 (RabbitMQ). Its docs, as markdown: https://massivejobs.net/llms-full.txt
Don't use the 0.4x API (JobsBuilder, PublishPeriodic, MassiveJobs.*.Hosting packages).
```

Working on MassiveJobs itself? The repository's [`AGENTS.md`](https://github.com/enadzan/massivejobs/blob/master/AGENTS.md)
has the build, the tests, the architecture and the rules for changes.
