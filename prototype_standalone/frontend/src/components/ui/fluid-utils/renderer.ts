/**
 * New, original WebGL2 fluid simulation renderer (stable fluids: advection, vorticity
 * confinement, Jacobi pressure solve). Written for Error Optimizer V4; not a recovered original.
 */
import { createDoubleFBO, createFBO, createProgram, deleteFBO, gridSize, type DoubleFBO, type FBO, type Program } from "./gl";
import { nextColor } from "./palette";
import * as S from "./shaders";

export type RendererOptions = {
  canvas: HTMLCanvasElement;
  /** Element whose pointer movement stirs the fluid. Defaults to window so UI above the canvas still stirs it. */
  pointerTarget?: Window | HTMLElement;
  simResolution?: number;
  dyeResolution?: number;
  maxPixelRatio?: number;
  motion?: FluidMotion;
};

export type FluidRenderer = {
  /** Resolves true once rendering started, false when WebGL2 is unavailable. */
  ready: Promise<boolean>;
  supported: boolean;
  dispose: () => void;
  /** full: normal flow; reduced: slow, gentle flow; off: rendering stops on the current still frame. */
  setMotion: (mode: FluidMotion) => void;
};
export type FluidMotion = "full" | "reduced" | "off";

const CFG = { pressureIters: 18, curl: 22, velocityDissipation: 0.25, dyeDissipation: 0.9, pressure: 0.8, radius: 0.22, force: 5200 };

export function createRenderer(opts: RendererOptions): FluidRenderer {
  const { canvas } = opts;
  const target = opts.pointerTarget ?? window;
  const simRes = opts.simResolution ?? 128;
  const dyeRes = opts.dyeResolution ?? 720;
  const maxDpr = opts.maxPixelRatio ?? 1.5;

  const gl = canvas.getContext("webgl2", { alpha: false, depth: false, stencil: false, antialias: false, preserveDrawingBuffer: false, powerPreference: "low-power" });
  if (!gl || !gl.getExtension("EXT_color_buffer_float")) {
    canvas.dataset["fluid"] = "unsupported";
    return { ready: Promise.resolve(false), supported: false, dispose: () => {}, setMotion: () => {} };
  }
  gl.getExtension("OES_texture_float_linear");

  let disposed = false, lost = false, raf = 0, last = performance.now(), idleTimer = 0;
  let programs: Record<string, Program> = {};
  let velocity: DoubleFBO, dye: DoubleFBO, pressure: DoubleFBO, divergence: FBO, curl: FBO;
  let quad: WebGLBuffer | null = null, vao: WebGLVertexArrayObject | null = null;
  let motion: FluidMotion = opts.motion ?? "full";
  const pointer = { x: 0.5, y: 0.5, dx: 0, dy: 0, moved: false, color: nextColor(), has: false };
  const queue: { x: number; y: number; dx: number; dy: number; color: [number, number, number] }[] = [];

  function initGL() {
    const g = gl!;
    programs = {
      clear: createProgram(g, S.baseVertex, S.clearFrag),
      splat: createProgram(g, S.baseVertex, S.splatFrag),
      advection: createProgram(g, S.baseVertex, S.advectionFrag),
      divergence: createProgram(g, S.baseVertex, S.divergenceFrag),
      curl: createProgram(g, S.baseVertex, S.curlFrag),
      vorticity: createProgram(g, S.baseVertex, S.vorticityFrag),
      pressure: createProgram(g, S.baseVertex, S.pressureFrag),
      gradient: createProgram(g, S.baseVertex, S.gradientFrag),
      display: createProgram(g, S.baseVertex, S.displayFrag),
    };
    vao = g.createVertexArray();
    g.bindVertexArray(vao);
    quad = g.createBuffer();
    g.bindBuffer(g.ARRAY_BUFFER, quad);
    g.bufferData(g.ARRAY_BUFFER, new Float32Array([-1, -1, -1, 1, 1, 1, 1, -1]), g.STATIC_DRAW);
    const idx = g.createBuffer();
    g.bindBuffer(g.ELEMENT_ARRAY_BUFFER, idx);
    g.bufferData(g.ELEMENT_ARRAY_BUFFER, new Uint16Array([0, 1, 2, 0, 2, 3]), g.STATIC_DRAW);
    g.vertexAttribPointer(0, 2, g.FLOAT, false, 0, 0);
    g.enableVertexAttribArray(0);
    resize(true);
  }

  function initTargets() {
    const g = gl!;
    const sim = gridSize(g, simRes), d = gridSize(g, dyeRes);
    const lin = g.LINEAR;
    velocity = createDoubleFBO(g, sim.width, sim.height, g.RG16F, g.RG, lin);
    dye = createDoubleFBO(g, d.width, d.height, g.RGBA16F, g.RGBA, lin);
    pressure = createDoubleFBO(g, sim.width, sim.height, g.R16F, g.RED, g.NEAREST);
    divergence = createFBO(g, sim.width, sim.height, g.R16F, g.RED, g.NEAREST);
    curl = createFBO(g, sim.width, sim.height, g.R16F, g.RED, g.NEAREST);
  }

  function freeTargets() {
    if (!velocity) return;
    for (const f of [velocity.read, velocity.write, dye.read, dye.write, pressure.read, pressure.write, divergence, curl]) deleteFBO(gl!, f);
  }

  function resize(force = false) {
    const dpr = Math.min(window.devicePixelRatio || 1, maxDpr);
    const w = Math.max(1, Math.floor(canvas.clientWidth * dpr));
    const h = Math.max(1, Math.floor(canvas.clientHeight * dpr));
    if (!force && canvas.width === w && canvas.height === h) return;
    canvas.width = w; canvas.height = h;
    freeTargets();
    initTargets();
    seed(5);
  }

  function blit(t: FBO | null) {
    const g = gl!;
    if (t) { g.viewport(0, 0, t.width, t.height); g.bindFramebuffer(g.FRAMEBUFFER, t.fbo); }
    else { g.viewport(0, 0, g.drawingBufferWidth, g.drawingBufferHeight); g.bindFramebuffer(g.FRAMEBUFFER, null); }
    g.drawElements(g.TRIANGLES, 6, g.UNSIGNED_SHORT, 0);
  }

  function use(name: string, texel: { texelX: number; texelY: number }) {
    const p = programs[name]!;
    gl!.useProgram(p.program);
    gl!.uniform2f(p.uniforms["texelSize"] ?? null, texel.texelX, texel.texelY);
    return p.uniforms;
  }

  function splat(x: number, y: number, dx: number, dy: number, color: [number, number, number]) {
    const g = gl!, aspect = canvas.width / canvas.height;
    let u = use("splat", velocity);
    g.uniform1i(u["uTarget"] ?? null, velocity.read.attach(0));
    g.uniform1f(u["aspectRatio"] ?? null, aspect);
    g.uniform2f(u["point"] ?? null, x, y);
    g.uniform3f(u["color"] ?? null, dx, dy, 0);
    g.uniform1f(u["radius"] ?? null, (CFG.radius / 100) * (aspect > 1 ? aspect : 1));
    blit(velocity.write); velocity.swap();
    u = use("splat", dye);
    g.uniform1i(u["uTarget"] ?? null, dye.read.attach(0));
    g.uniform3f(u["color"] ?? null, color[0], color[1], color[2]);
    blit(dye.write); dye.swap();
  }

  function seed(n: number) {
    for (let i = 0; i < n; i++) {
      const a = Math.random() * Math.PI * 2;
      queue.push({ x: Math.random(), y: Math.random(), dx: Math.cos(a) * 600, dy: Math.sin(a) * 600, color: nextColor(0.32) });
    }
  }

  function step(dt: number) {
    const g = gl!;
    g.disable(g.BLEND);
    let u = use("curl", velocity);
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(0)); blit(curl);

    u = use("vorticity", velocity);
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(0));
    g.uniform1i(u["uCurl"] ?? null, curl.attach(1));
    g.uniform1f(u["curl"] ?? null, CFG.curl); g.uniform1f(u["dt"] ?? null, dt);
    blit(velocity.write); velocity.swap();

    u = use("divergence", velocity);
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(0)); blit(divergence);

    u = use("clear", pressure);
    g.uniform1i(u["uTexture"] ?? null, pressure.read.attach(0)); g.uniform1f(u["value"] ?? null, CFG.pressure);
    blit(pressure.write); pressure.swap();

    u = use("pressure", velocity);
    g.uniform1i(u["uDivergence"] ?? null, divergence.attach(0));
    for (let i = 0; i < CFG.pressureIters; i++) {
      g.uniform1i(u["uPressure"] ?? null, pressure.read.attach(1));
      blit(pressure.write); pressure.swap();
    }

    u = use("gradient", velocity);
    g.uniform1i(u["uPressure"] ?? null, pressure.read.attach(0));
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(1));
    blit(velocity.write); velocity.swap();

    u = use("advection", velocity);
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(0));
    g.uniform1i(u["uSource"] ?? null, velocity.read.attach(0));
    g.uniform1f(u["dt"] ?? null, dt); g.uniform1f(u["dissipation"] ?? null, CFG.velocityDissipation);
    blit(velocity.write); velocity.swap();

    g.uniform2f(u["texelSize"] ?? null, velocity.texelX, velocity.texelY);
    g.uniform1i(u["uVelocity"] ?? null, velocity.read.attach(0));
    g.uniform1i(u["uSource"] ?? null, dye.read.attach(1));
    g.uniform1f(u["dissipation"] ?? null, CFG.dyeDissipation);
    blit(dye.write); dye.swap();
  }

  function render() {
    const u = use("display", { texelX: 1 / canvas.width, texelY: 1 / canvas.height });
    gl!.uniform1i(u["uTexture"] ?? null, dye.read.attach(0));
    gl!.uniform3f(u["base"] ?? null, 0.018, 0.026, 0.05);
    blit(null);
  }

  function frame(now: number) {
    raf = 0;
    if (disposed || lost) return;
    const dt = Math.min((now - last) / 1000, 1 / 30) * (motion === "reduced" ? 0.3 : 1);
    last = now;
    resize();
    while (queue.length) { const s = queue.shift()!; splat(s.x, s.y, s.dx, s.dy, s.color); }
    if (pointer.moved) {
      pointer.moved = false;
      const f = CFG.force * (motion === "reduced" ? 0.35 : 1);
      splat(pointer.x, pointer.y, pointer.dx * f, pointer.dy * f, pointer.color);
    }
    step(dt);
    render();
    schedule();
  }

  function schedule() {
    if (!raf && !disposed && !lost && !document.hidden && motion !== "off") raf = requestAnimationFrame(frame);
  }

  const onMove = (e: Event) => {
    if (motion === "off") return;
    const p = e as PointerEvent;
    const r = canvas.getBoundingClientRect();
    if (!r.width || !r.height) return;
    const x = (p.clientX - r.left) / r.width, y = 1 - (p.clientY - r.top) / r.height;
    if (!pointer.has) { pointer.has = true; pointer.x = x; pointer.y = y; return; }
    const aspect = r.width / r.height;
    pointer.dx = (x - pointer.x) * (aspect < 1 ? aspect : 1);
    pointer.dy = (y - pointer.y) / (aspect > 1 ? aspect : 1);
    pointer.x = x; pointer.y = y;
    pointer.moved = Math.abs(pointer.dx) + Math.abs(pointer.dy) > 0;
  };
  const onDown = () => { pointer.color = nextColor(0.28); };
  const onLeave = () => { pointer.has = false; };
  const onVisibility = () => { last = performance.now(); schedule(); };
  const onLost = (e: Event) => { e.preventDefault(); lost = true; if (raf) cancelAnimationFrame(raf); raf = 0; };
  const onRestored = () => { lost = false; initGL(); last = performance.now(); schedule(); };

  target.addEventListener("pointermove", onMove, { passive: true });
  target.addEventListener("pointerdown", onDown, { passive: true });
  document.documentElement.addEventListener("pointerleave", onLeave);
  document.addEventListener("visibilitychange", onVisibility);
  canvas.addEventListener("webglcontextlost", onLost);
  canvas.addEventListener("webglcontextrestored", onRestored);

  // Gentle ambient stirring so the field stays alive without input; none while motion is off.
  function startIdle() {
    window.clearInterval(idleTimer);
    idleTimer = 0;
    if (motion === "off") return;
    idleTimer = window.setInterval(() => { if (!document.hidden) seed(1); }, motion === "reduced" ? 9000 : 3800);
  }

  let ready: Promise<boolean>;
  try {
    initGL();
    canvas.dataset["fluid"] = "running";
    canvas.dataset["fluidMotion"] = motion;
    startIdle();
    // Off still paints one still frame so the static backdrop is there.
    ready = new Promise((resolve) => { requestAnimationFrame((t) => { frame(t); resolve(true); }); });
  } catch (err) {
    console.warn("[fluid] renderer failed to start", err);
    canvas.dataset["fluid"] = "unsupported";
    ready = Promise.resolve(false);
  }

  return {
    ready,
    supported: true,
    dispose() {
      if (disposed) return;
      disposed = true;
      if (raf) cancelAnimationFrame(raf);
      window.clearInterval(idleTimer);
      target.removeEventListener("pointermove", onMove);
      target.removeEventListener("pointerdown", onDown);
      document.documentElement.removeEventListener("pointerleave", onLeave);
      document.removeEventListener("visibilitychange", onVisibility);
      canvas.removeEventListener("webglcontextlost", onLost);
      canvas.removeEventListener("webglcontextrestored", onRestored);
      if (!gl.isContextLost()) {
        freeTargets();
        for (const p of Object.values(programs)) gl.deleteProgram(p.program);
        if (quad) gl.deleteBuffer(quad);
        if (vao) gl.deleteVertexArray(vao);
      }
      delete canvas.dataset["fluid"];
    },
    setMotion(mode) {
      if (mode === motion || disposed) return;
      motion = mode;
      canvas.dataset["fluidMotion"] = mode;
      startIdle();
      if (mode === "off") {
        if (raf) cancelAnimationFrame(raf);
        raf = 0;
        queue.length = 0;
        pointer.moved = false;
      } else {
        last = performance.now();
        schedule();
      }
    },
  };
}
