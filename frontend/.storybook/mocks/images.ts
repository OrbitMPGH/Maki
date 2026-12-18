import { http, HttpResponse } from 'msw'
import { api } from './api'
import {
  bannerSvg,
  coverSvg,
  mosaicSvg,
  noticeSvg,
  pageSvg,
  readerPageSvg,
  spreadSvg,
  stripSvg,
  type MockImageResponse,
} from './imageSvg'

function toHttpResponse(res: MockImageResponse) {
  return new HttpResponse(res.body ?? null, {
    status: res.status,
    headers: res.contentType ? { 'Content-Type': res.contentType } : undefined,
  })
}

/** `titleFor` turns a seed into the caption printed on generated pages (a series id into its title). */
export const imageHandlers = (titleFor: (seed: string) => string = (seed) => seed) => [
  // The real cover route, for any fixture that carries a server-shaped coverUrl.
  http.get(api('/mediacover/:id/:file'), ({ params }) => toHttpResponse(coverSvg(String(params.id)))),
  http.get('/mock/cover/:seed', ({ params }) => toHttpResponse(coverSvg(String(params.seed).replace(/\.svg$/, '')))),
  http.get(api('/signin/mosaic.webp'), () => toHttpResponse(mosaicSvg())),
  http.get('/mock/page/:seed/:n', ({ params }) =>
    toHttpResponse(pageSvg(String(params.seed), String(params.n).replace(/\.svg$/, ''), titleFor)),
  ),
  http.get('/mock/spread/:seed/:n', ({ params }) =>
    toHttpResponse(spreadSvg(String(params.seed), String(params.n).replace(/\.svg$/, ''), titleFor)),
  ),
  http.get('/mock/strip/:seed/:n', ({ params }) =>
    toHttpResponse(stripSvg(String(params.seed), String(params.n).replace(/\.svg$/, ''), titleFor)),
  ),
  http.get('/mock/banner/:seed', ({ params }) => toHttpResponse(bannerSvg(String(params.seed).replace(/\.svg$/, '')))),
  http.get(api('/reader/chapter/:id/page/:n'), ({ params, request }) =>
    toHttpResponse(
      readerPageSvg(String(params.id), String(params.n), new URL(request.url).searchParams.get('v'), titleFor),
    ),
  ),
  http.get(api('/reader/chapter/:id/thumb/:n'), ({ params }) =>
    toHttpResponse(pageSvg(String(params.id), String(params.n), titleFor)),
  ),
  // A server upscale: the same page, so a swap is visible only through the element that shows it.
  http.get(api('/reader/chapter/:id/page/:n/enhanced'), ({ params }) =>
    toHttpResponse(pageSvg(String(params.id), String(params.n), titleFor)),
  ),
  // The hub-down poller asks with HEAD whether the upscale is there.
  http.head(api('/reader/chapter/:id/page/:n/enhanced'), () => new HttpResponse(null, { status: 200 })),
  http.get(api('/creditgroups/notices/:id/image'), ({ params }) => toHttpResponse(noticeSvg(String(params.id)))),
]
