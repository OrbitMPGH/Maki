import type { StorybookConfig } from '@storybook/react-vite';
import type { Plugin } from 'vite';

const IMAGE_ROUTE = /^\/(mock\/|api\/v1\/mediacover\/|api\/v1\/signin\/mosaic\.webp|api\/v1\/creditgroups\/notices\/\d+\/image|api\/v1\/reader\/chapter\/[^/]+\/(page|thumb)\/|api\/v1\/preview\/[^/]+\/page\/|api\/v1\/health\/files\/[^/]+\/pages\/|api\/v1\/health\/operations\/[^/]+\/candidates\/[^/]+\/pages\/)/;

// msw's Service Worker answers <img> requests in a normal browser. Where none can register,
// preview.tsx mocks by patching fetch and XHR instead, which images never use, so they reach this
// server and get the same generated SVGs here.
function mockImages(): Plugin {
  let resolverPromise: Promise<{ resolveMockImage: (url: string, titleFor?: (seed: string) => string, minimal?: boolean) => { status: number; contentType?: string; body?: string } | null }> | null = null;
  const responseCache = new Map<string, { status: number; contentType?: string; body?: string } | null>();
  return {
    name: 'maki-mock-images',
    configureServer(server) {
      server.middlewares.use(async (req, res, next) => {
        if ((req.method !== 'GET' && req.method !== 'HEAD') || !req.url || !IMAGE_ROUTE.test(req.url)) return next();
        try {
          let response = responseCache.get(req.url);
          if (response === undefined) {
            resolverPromise ??= server.ssrLoadModule('/.storybook/mocks/imageSvg.ts') as typeof resolverPromise;
            const { resolveMockImage } = await resolverPromise!;
            response = resolveMockImage(req.url, undefined, standaloneVitest);
            if (responseCache.size < 2000) responseCache.set(req.url, response);
          }
          if (!response) return next();
          res.statusCode = response.status;
          if (response.contentType) res.setHeader('Content-Type', response.contentType);
          res.setHeader('Cache-Control', standaloneVitest ? 'public, max-age=31536000, immutable' : 'public, max-age=3600');
          res.end(req.method === 'HEAD' || !response.body ? undefined : response.body);
        } catch (error) {
          resolverPromise = null;
          next(error);
        }
      });
    },
  };
}

const standaloneVitest = process.env.VITEST === 'true' && process.env.VITEST_STORYBOOK !== 'true';

const config: StorybookConfig = {
  ...(standaloneVitest ? { typescript: { reactDocgen: false } } : {}),
  "stories": standaloneVitest
    ? ["../src/**/*.stories.@(js|jsx|mjs|ts|tsx)"]
    : [
        "../src/**/*.mdx",
        "../src/**/*.stories.@(js|jsx|mjs|ts|tsx)"
      ],
  "addons": standaloneVitest
    ? [
        "@storybook/addon-vitest",
        "msw-storybook-addon"
      ]
    : [
        "@chromatic-com/storybook",
        "@storybook/addon-vitest",
        "@storybook/addon-a11y",
        "@storybook/addon-docs",
        "@storybook/addon-mcp",
        "msw-storybook-addon"
      ],
  "framework": "@storybook/react-vite",
  viteFinal: (config) => ({ ...config, plugins: [...(config.plugins ?? []), mockImages()] })
};
export default config;
