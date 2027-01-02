import type { Rgb } from './math'
import type { Camera } from './camera'
import { turnMatrix } from './camera'
import { C0, DIM, E0, F, H, INK, O, ORD, R, RX, RY, RZ, SK, U0, U1, V0, V1, W, X, Y, Z } from './pieces'

/**
 * Draws a few thousand flat pieces in one WebGL scene. It knows nothing about the year: a page says
 * where its pieces are, and what lies between two pages follows from them.
 */

/** Numbers per instance: the piece itself, then its shadow's reach and its light edge. */
const STRIDE = 28
/** Pieces nearer to the eye than this are not drawn. */
const NEAR = 24
const FAR_AWAY = 1e12

const VERTEX = `#version 300 es
precision highp float;
layout(location=0) in vec2 q; layout(location=1) in vec4 a0; layout(location=2) in vec4 a1; layout(location=3) in vec4 a2;
layout(location=4) in vec4 a3; layout(location=5) in vec4 a4; layout(location=6) in vec4 a5; layout(location=7) in vec4 a6;
uniform vec2 uR, uPar, uShift; uniform vec3 uPiv, uCam; uniform mat3 uRot; uniform float uF;
out vec2 vL, vUv; out float vD; flat out vec4 vS, vC, vE, vX; flat out float vO;
void main(){
  float pad=max(1.5,a6.x*1.05); vec2 wh=a1.xy; vec2 l=q*(wh+2.*pad); vL=l;
  vUv=mix(a5.xy,a5.zw,vec2(l.x+a2.w*l.y,l.y)/max(wh,vec2(.001))+.5);
  vS=a1; vC=a3; vE=a4; vX=a6; vO=a0.w;
  vec3 p=vec3(l.x+a2.w*l.y,l.y,0.);
  float c=cos(a2.z),s=sin(a2.z); p.xy=mat2(c,s,-s,c)*p.xy;
  c=cos(a2.x);s=sin(a2.x); p.yz=mat2(c,s,-s,c)*p.yz;
  c=cos(a2.y);s=sin(a2.y); p.xz=mat2(c,-s,s,c)*p.xz;
  p+=a0.xyz; p.xy+=uPar*p.z;
  vec3 v=uRot*(p-uPiv)+uPiv-uCam; vD=-v.z;
  gl_Position=vec4((v.x*uF+uShift.x*vD)*2./uR.x,-(v.y*uF+uShift.y*vD)*2./uR.y,0.,vD);
}`

const FRAGMENT = `#version 300 es
precision highp float; precision highp sampler2DArray;
uniform sampler2DArray uLo,uHi,uXl; uniform vec3 uG; uniform vec2 uFog;
in vec2 vL, vUv; in float vD; flat in vec4 vS, vC, vE, vX; flat in float vO; out vec4 o;
float box(vec2 p, vec2 b, float r){ vec2 q=abs(p)-b+r; return length(max(q,0.))+min(max(q.x,q.y),0.)-r; }
void main(){
  vec2 b=vS.xy*.5; float sd=box(vL,b,min(vS.z,min(b.x,b.y)));
  float fw=max(length(vec2(dFdx(sd),dFdy(sd))),1e-4), fog=1.-exp(-max(0.,vD-uFog.y)*uFog.x);
  float a; vec3 col; vec2 dx=dFdx(vUv), dy=dFdy(vUv);
  if(vX.x>0.){ a=(1.-smoothstep(-vX.x,vX.x,sd)); a*=a*(1.-fog); col=uG*.12; }
  else {
    a=1.-smoothstep(-.5,.5,sd/fw); col=vC.rgb;
    if(vE.w>=0.){
      vec4 q=vE.w>1999.?textureGrad(uXl,vec3(vUv,vE.w-2000.),dx,dy):vE.w>999.?textureGrad(uHi,vec3(vUv,vE.w-1000.),dx,dy):textureGrad(uLo,vec3(vUv,vE.w),dx,dy);
      vec3 t=q.rgb/max(q.a,.004); a*=q.a; float l=dot(t,vec3(.3,.59,.11));
      col=mix(t,mix(vC.rgb,vE.rgb,smoothstep(.04,.96,l)),vC.w);
      if(vX.y>0.){ float line=smoothstep(-2.2,-1.2,sd/fw); col=mix(col,vec3(1.),line*vX.y); }
    }
    col=mix(col,uG,vS.w); col=mix(col,uG,fog);
  }
  a*=vO*smoothstep(30.,240.,vD); o=vec4(col*a,a);
}`

const UNIFORMS = ['uR', 'uPar', 'uShift', 'uPiv', 'uCam', 'uRot', 'uF', 'uG', 'uFog', 'uLo', 'uHi', 'uXl'] as const
type Uniform = (typeof UNIFORMS)[number]

export interface Shelf {
  w: number
  h: number
  n: number
}
/** The three sizes of picture: every series, the ones seen up close, and what is printed on the card. */
export type Shelves = readonly [lo: Shelf, hi: Shelf, xl: Shelf]
export const HI = 1000
export const XL = 2000

type Draw = (g: CanvasRenderingContext2D, w: number, h: number) => void

export interface Shade {
  /** How far a piece's shadow reaches, as a share of its width. 0 for none. */
  cast: Float32Array
  /** Whether a piece has a thin light edge. */
  line: Uint8Array
}

type Projected = [x: number, y: number, scale: number]

/** How far the eye stands from the screen, for a stage of this size. */
export const focal = (w: number, h: number): number => Math.max(h * 1.15, w * 0.62)

/** Where a point ends up on the screen, and how large a unit is there. */
export function project({ w, h, f }: { w: number; h: number; f: number }, x: number, y: number, z: number, cam: Camera): Projected {
  const m = turnMatrix(cam)
  const cx = w / 2
  const cy = h / 2
  const a = x - cx - cam.px
  const b = y - cy - cam.py
  const c = z - cam.pz
  const vx = m[0] * a + m[3] * b + m[6] * c + cam.px - cam.x
  const vy = m[1] * a + m[4] * b + m[7] * c + cam.py - cam.y
  const d = f + cam.z - cam.pz - (m[2] * a + m[5] * b + m[8] * c)
  return [cx + (vx * f) / d, cy + (vy * f) / d, f / d]
}

export class Engine {
  readonly canvas: HTMLCanvasElement
  /** The size of the stage in CSS pixels, and how far the eye is from the screen. */
  w = 0
  h = 0
  f = 1
  /** How far the depth follows the pointer, in pixels. */
  parallax: [number, number] = [0, 0]
  /** Moves the finished picture on the screen, in pixels. */
  shift: [number, number] = [0, 0]
  ground: Rgb = [0, 0, 0]
  /** Below 1 on a machine that cannot keep up: fewer pixels, same picture. */
  quality = 1
  /** This browser has no WebGL 2, so nothing will ever be drawn. */
  readonly plain: boolean
  onRestored: (() => void) | null = null

  private gl: WebGL2RenderingContext | null = null
  private uniforms = {} as Record<Uniform, WebGLUniformLocation | null>
  private instances: WebGLBuffer | null = null
  private readonly shelves: Shelves
  private readonly pics = new Map<number, Draw>()
  /** Where the whole stage lies on the canvas when only a part of it is drawn. */
  private view: [number, number, number, number] | null = null
  private order: number[] = []
  private key = new Float64Array(0)
  private data = new Float32Array(0)

  constructor(canvas: HTMLCanvasElement, shelves: Shelves) {
    this.canvas = canvas
    this.shelves = shelves
    this.init()
    this.plain = this.gl === null
    canvas.addEventListener('webglcontextlost', this.lost)
    canvas.addEventListener('webglcontextrestored', this.restored)
  }

  dispose(): void {
    this.canvas.removeEventListener('webglcontextlost', this.lost)
    this.canvas.removeEventListener('webglcontextrestored', this.restored)
    this.pics.clear()
    // Browsers keep only so many contexts, and waiting for the collector holds the textures for minutes.
    this.gl?.getExtension('WEBGL_lose_context')?.loseContext()
    this.gl = null
  }

  /** Whether a drawing made now comes out: a lost context draws nothing and says nothing. */
  get drawing(): boolean {
    return this.gl !== null && !this.gl.isContextLost()
  }

  private readonly lost = (e: Event) => {
    e.preventDefault()
    this.gl = null
  }

  private readonly restored = () => {
    this.init()
    for (const [lay, draw] of this.pics) this.upload(lay, draw)
    this.finishPictures()
    this.size(this.w, this.h)
    this.onRestored?.()
  }

  private init(): void {
    const gl = this.canvas.getContext('webgl2', {
      alpha: true,
      antialias: false,
      depth: false,
      powerPreference: 'high-performance',
    })
    this.gl = gl
    if (!gl) return
    const program = gl.createProgram()
    for (const [type, source] of [
      [gl.VERTEX_SHADER, VERTEX],
      [gl.FRAGMENT_SHADER, FRAGMENT],
    ] as const) {
      const shader = gl.createShader(type)
      if (!shader) {
        if (!gl.isContextLost()) throw new Error('Could not create a shader')
        // Lost again already: the browser says so once more when it is back.
        this.gl = null
        return
      }
      gl.shaderSource(shader, source)
      gl.compileShader(shader)
      gl.attachShader(program, shader)
    }
    gl.linkProgram(program)
    if (!gl.getProgramParameter(program, gl.LINK_STATUS) && !gl.isContextLost()) {
      throw new Error(`Rewind's shaders did not link: ${gl.getProgramInfoLog(program)}`)
    }
    gl.useProgram(program)
    for (const name of UNIFORMS) this.uniforms[name] = gl.getUniformLocation(program, name)

    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer())
    gl.bufferData(gl.ARRAY_BUFFER, new Float32Array([-0.5, -0.5, 0.5, -0.5, -0.5, 0.5, 0.5, 0.5]), gl.STATIC_DRAW)
    gl.enableVertexAttribArray(0)
    gl.vertexAttribPointer(0, 2, gl.FLOAT, false, 0, 0)
    this.instances = gl.createBuffer()
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instances)
    for (let i = 0; i < 7; i++) {
      gl.enableVertexAttribArray(i + 1)
      gl.vertexAttribPointer(i + 1, 4, gl.FLOAT, false, STRIDE * 4, i * 16)
      gl.vertexAttribDivisor(i + 1, 1)
    }
    gl.enable(gl.BLEND)
    gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA)

    const sharp = gl.getExtension('EXT_texture_filter_anisotropic')
    this.shelves.forEach(({ w, h, n }, unit) => {
      gl.activeTexture(gl.TEXTURE0 + unit)
      gl.bindTexture(gl.TEXTURE_2D_ARRAY, gl.createTexture())
      gl.texStorage3D(gl.TEXTURE_2D_ARRAY, Math.min(9, Math.floor(Math.log2(Math.max(w, h))) + 1), gl.RGBA8, w, h, n)
      gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_MIN_FILTER, gl.LINEAR_MIPMAP_LINEAR)
      gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE)
      gl.texParameteri(gl.TEXTURE_2D_ARRAY, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE)
      if (sharp) gl.texParameterf(gl.TEXTURE_2D_ARRAY, sharp.TEXTURE_MAX_ANISOTROPY_EXT, 4)
    })
    gl.uniform1i(this.uniforms.uLo, 0)
    gl.uniform1i(this.uniforms.uHi, 1)
    gl.uniform1i(this.uniforms.uXl, 2)
    gl.pixelStorei(gl.UNPACK_PREMULTIPLY_ALPHA_WEBGL, true)
  }

  /** Puts a drawing on its layer. Call `finishPictures` after the last one. */
  picture(lay: number, draw: Draw): void {
    this.pics.set(lay, draw)
    this.upload(lay, draw)
  }

  private upload(lay: number, draw: Draw): void {
    const { gl } = this
    if (!gl) return
    const unit = Math.floor(lay / 1000)
    const { w, h } = this.shelves[unit]
    const canvas = document.createElement('canvas')
    canvas.width = w
    canvas.height = h
    const g = canvas.getContext('2d')
    if (!g) return
    g.imageSmoothingQuality = 'high'
    draw(g, w, h)
    gl.activeTexture(gl.TEXTURE0 + unit)
    gl.texSubImage3D(gl.TEXTURE_2D_ARRAY, 0, 0, 0, lay % 1000, w, h, 1, gl.RGBA, gl.UNSIGNED_BYTE, canvas)
  }

  finishPictures(): void {
    const { gl } = this
    if (!gl) return
    for (let unit = 0; unit < this.shelves.length; unit++) {
      gl.activeTexture(gl.TEXTURE0 + unit)
      gl.generateMipmap(gl.TEXTURE_2D_ARRAY)
    }
  }

  size(w: number, h: number): void {
    this.w = w
    this.h = h
    this.f = focal(w, h)
    let ratio = Math.min(2, window.devicePixelRatio || 1) * this.quality
    while (w * h * ratio * ratio > 7e6) ratio *= 0.9
    this.canvas.width = Math.max(1, Math.round(w * ratio))
    this.canvas.height = Math.max(1, Math.round(h * ratio))
  }

  project(x: number, y: number, z: number, cam: Camera): Projected {
    return project(this, x, y, z, cam)
  }

  /**
   * One frame at an exact size on a canvas of its own. It is the scene that is on the screen drawn
   * again, so what is saved is what was seen. With `part`, only that part of it, as sharp as the screen.
   */
  still(w: number, h: number, pieces: Float32Array, lay: Int16Array, cam: Camera, shade: Shade, part?: DOMRect): HTMLCanvasElement {
    const { w: w0, h: h0, parallax } = this
    const copy = document.createElement('canvas')
    const ratio = part ? Math.min(2, window.devicePixelRatio || 1) : 1
    this.w = w
    this.h = h
    this.f = focal(w, h)
    copy.width = this.canvas.width = Math.max(1, Math.round((part?.width ?? w) * ratio))
    copy.height = this.canvas.height = Math.max(1, Math.round((part?.height ?? h) * ratio))
    this.parallax = [0, 0]
    this.view = part ? [-part.left * ratio, (part.bottom - h) * ratio, w * ratio, h * ratio] : null
    this.draw(pieces, lay, cam, shade)
    this.view = null
    copy.getContext('2d')?.drawImage(this.canvas, 0, 0)
    this.parallax = parallax
    this.size(w0, h0)
    return copy
  }

  draw(st: Float32Array, lay: Int16Array, cam: Camera, shade: Shade): void {
    const { gl, w, h, f } = this
    if (!gl) return
    const n = lay.length
    const m = turnMatrix(cam)
    const px = w / 2 + cam.px
    const py = h / 2 + cam.py
    const pz = cam.pz
    if (this.order.length !== n) {
      this.order = Array.from({ length: n }, (_, i) => i)
      this.key = new Float64Array(n)
      this.data = new Float32Array(n * STRIDE * 2)
    }
    const { key, order, data } = this
    for (let i = 0; i < n; i++) {
      const o = i * F
      if (st[o + O] < 0.004 || st[o + W] < 0.05 || st[o + H] < 0.05) {
        key[i] = FAR_AWAY
        continue
      }
      const depth = m[2] * (st[o + X] - px) + m[5] * (st[o + Y] - py) + m[8] * (st[o + Z] - pz) + pz - cam.z
      key[i] = f - depth < NEAR ? FAR_AWAY : st[o + ORD] * 1e4 + depth
    }
    order.sort((a, b) => key[a] - key[b])

    let k = 0
    const add = (i: number, reach: number) => {
      const o = i * F
      // The shader counts from the middle of the screen.
      data[k] = st[o + X] - w / 2
      data[k + 1] = st[o + Y] - h / 2 + reach * 0.55
      data[k + 2] = st[o + Z]
      data[k + 3] = reach ? st[o + O] * 0.6 : st[o + O]
      data[k + 4] = st[o + W]
      data[k + 5] = st[o + H]
      data[k + 6] = st[o + R]
      data[k + 7] = st[o + DIM]
      data[k + 8] = st[o + RX]
      data[k + 9] = st[o + RY]
      data[k + 10] = st[o + RZ]
      data[k + 11] = st[o + SK]
      for (let j = 0; j < 3; j++) {
        data[k + 12 + j] = st[o + C0 + j]
        data[k + 16 + j] = st[o + E0 + j]
      }
      data[k + 15] = st[o + INK]
      data[k + 19] = lay[i]
      data[k + 20] = st[o + U0]
      data[k + 21] = st[o + V0]
      data[k + 22] = st[o + U1]
      data[k + 23] = st[o + V1]
      data[k + 24] = reach
      data[k + 25] = shade.line[i] && st[o + W] > 30 ? 0.12 * (1 - st[o + INK]) : 0
      data[k + 26] = 0
      data[k + 27] = 0
      k += STRIDE
    }
    for (const i of order) {
      if (key[i] >= FAR_AWAY) break
      const cast = shade.cast[i]
      if (cast) add(i, Math.min(54, st[i * F + W] * cast))
      add(i, 0)
    }

    const u = this.uniforms
    gl.viewport(...(this.view ?? [0, 0, this.canvas.width, this.canvas.height]))
    gl.clearColor(0, 0, 0, 0)
    gl.clear(gl.COLOR_BUFFER_BIT)
    if (!k) return
    gl.uniform2f(u.uR, w, h)
    gl.uniform2f(u.uPar, this.parallax[0] / f, this.parallax[1] / f)
    gl.uniform2f(u.uShift, this.shift[0], this.shift[1])
    gl.uniform3f(u.uPiv, cam.px, cam.py, pz)
    gl.uniform3f(u.uCam, cam.x, cam.y, f + cam.z)
    gl.uniformMatrix3fv(u.uRot, false, m)
    gl.uniform1f(u.uF, f)
    gl.uniform3f(u.uG, this.ground[0] / 255, this.ground[1] / 255, this.ground[2] / 255)
    gl.uniform2f(u.uFog, cam.fog / 1000, f + cam.near)
    gl.bindBuffer(gl.ARRAY_BUFFER, this.instances)
    gl.bufferData(gl.ARRAY_BUFFER, data.subarray(0, k), gl.DYNAMIC_DRAW)
    gl.drawArraysInstanced(gl.TRIANGLE_STRIP, 0, 4, k / STRIDE)
  }
}
