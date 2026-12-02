# MassiveJobs website

The landing page and the docs, built with [Astro](https://astro.build) and [Starlight](https://starlight.astro.build) into
static files. Same tooling as the XactJobs site; its own look (graphite and the logo's red, Space Grotesk, IBM Plex).

- `src/pages/index.astro` - the landing page, with its layout in `src/layouts/Landing.astro` and its parts in `src/components/`
  (`Pipeline.astro` is the hero's animated diagram of the queues)
- `src/content/docs/docs/` - the docs pages, served under `/docs/`. The sidebar is in `src/sidebar.mjs`
- `src/components/StarlightBanner.astro` - the "1.0 preview" notice above every docs page: remove it once 1.0 is on NuGet
- `src/pages/llms.txt.ts`, `src/pages/llms-full.txt.ts` - `/llms.txt` (an index of the docs) and `/llms-full.txt` (all the docs as markdown), generated from the docs pages
- `src/pages/robots.txt.ts` - `/robots.txt`: everything may be crawled, and the sitemap's address (Starlight generates `/sitemap-index.xml`)
- `src/styles/theme.css` - the colors (one accent and warm neutrals) and fonts, shared by the docs and the landing page; `landing.css` is the landing page's

The docs follow the code: a change to the API, an option or a default updates them too. Their code samples must compile
against the current API.

## Run it locally

It needs Node.js 22.23 or later (Astro 7).

```bash
cd website
npm ci
npm run dev        # http://localhost:4321/, reloads on changes
npm run build      # the static site, in dist/
npm run preview    # serves dist/ (Astro 7 runs it in the background: npx astro preview stop)
```

## Deployment

`.github/workflows/website.yml` builds the site and deploys it to GitHub Pages on every push to `master` that changes
`website/` or the workflow, and on demand (Actions > Website > Run workflow). `website-check.yml` builds it on pull requests.
The repository's Settings > Pages > Source must be "GitHub Actions" once.

## The domain

The site is meant for `https://massivejobs.net/` (the packages' project URL). The address is set in three places, which must agree:

1. `SITE_URL` in `site.config.mjs`. The links, the canonical URLs, the sitemap, `/robots.txt` and `/llms.txt` are built from it. A path in it, like
   the GitHub Pages project URL `https://enadzan.github.io/massivejobs/`, would be the base path of every page and asset.
2. `public/CNAME`, the host name.
3. The repository's Settings > Pages > Custom domain, with its DNS records. With a workflow deployment, GitHub takes the domain from
   this setting, not from the CNAME file.

Until the domain points at GitHub Pages, set `SITE_URL` to the project URL and delete `public/CNAME`.
