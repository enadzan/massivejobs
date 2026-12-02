// @ts-check
import { defineConfig, fontProviders } from 'astro/config';
import starlight from '@astrojs/starlight';
import { SITE_URL, GITHUB_URL } from './site.config.mjs';
import { sidebar } from './src/sidebar.mjs';

const siteUrl = new URL(SITE_URL);
const base = siteUrl.pathname.replace(/\/$/, '');

export default defineConfig({
  site: siteUrl.origin,
  // '/massivejobs' on the GitHub Pages project URL, '/' on a domain of its own
  base: base || '/',
  trailingSlash: 'ignore',
  output: 'static',
  redirects: {
    // the destination isn't prefixed with the base path on its own
    '/docs': `${base}/docs/getting-started/`,
  },
  // self-hosted from the npm packages: preloaded, with a fallback font adjusted to their metrics, so the text doesn't shift
  fonts: [
    {
      provider: fontProviders.local(),
      name: 'Space Grotesk',
      cssVariable: '--font-display',
      fallbacks: ['ui-sans-serif', 'system-ui', 'sans-serif'],
      options: {
        variants: [{ src: ['@fontsource-variable/space-grotesk/files/space-grotesk-latin-wght-normal.woff2'], weight: '300 700', style: 'normal' }],
      },
    },
    {
      provider: fontProviders.local(),
      name: 'IBM Plex Sans',
      cssVariable: '--font-body',
      fallbacks: ['ui-sans-serif', 'system-ui', 'sans-serif'],
      options: {
        variants: [
          { src: ['@fontsource-variable/ibm-plex-sans/files/ibm-plex-sans-latin-wght-normal.woff2'], weight: '100 700', style: 'normal' },
          { src: ['@fontsource-variable/ibm-plex-sans/files/ibm-plex-sans-latin-wght-italic.woff2'], weight: '100 700', style: 'italic' },
        ],
      },
    },
    {
      provider: fontProviders.local(),
      name: 'IBM Plex Mono',
      cssVariable: '--font-mono',
      fallbacks: ['ui-monospace', 'monospace'],
      options: {
        variants: [
          { src: ['@fontsource/ibm-plex-mono/files/ibm-plex-mono-latin-400-normal.woff2'], weight: '400', style: 'normal' },
          { src: ['@fontsource/ibm-plex-mono/files/ibm-plex-mono-latin-500-normal.woff2'], weight: '500', style: 'normal' },
        ],
      },
    },
  ],
  integrations: [
    starlight({
      title: 'MassiveJobs',
      description: 'Distributed background jobs for .NET on RabbitMQ: immediate, scheduled, periodic and retried jobs, run by workers in your own apps.',
      logo: {
        src: './src/assets/logo.svg',
        alt: 'MassiveJobs',
      },
      favicon: '/favicon.svg',
      // src/pages/404.astro, in the landing page's layout
      disable404Route: true,
      social: [{ icon: 'github', label: 'GitHub', href: GITHUB_URL }],
      editLink: { baseUrl: `${GITHUB_URL}/edit/master/website/` },
      customCss: ['./src/styles/theme.css'],
      components: {
        // adds the fonts
        Head: './src/components/StarlightHead.astro',
        // the 1.0 notice above every page
        Banner: './src/components/StarlightBanner.astro',
      },
      expressiveCode: {
        themes: ['vitesse-dark', 'vitesse-light'],
        styleOverrides: {
          borderRadius: '0',
          borderColor: 'var(--sl-color-hairline)',
          frames: { shadowColor: 'transparent' },
        },
        // a first-line comment like "// Program.cs" is a comment, not a file name for the frame's title
        frames: { extractFileNameFromCode: false },
      },
      sidebar,
    }),
  ],
});
