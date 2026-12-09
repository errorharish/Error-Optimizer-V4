// Small WebGL2 helpers: programs, framebuffers and ping-pong targets.
export type Program = { program: WebGLProgram; uniforms: Record<string, WebGLUniformLocation | null> };
export type FBO = { texture: WebGLTexture; fbo: WebGLFramebuffer; width: number; height: number; texelX: number; texelY: number; attach: (id: number) => number };
export type DoubleFBO = { width: number; height: number; texelX: number; texelY: number; read: FBO; write: FBO; swap: () => void };

function compile(gl: WebGL2RenderingContext, type: number, src: string): WebGLShader {
  const s = gl.createShader(type);
  if (!s) throw new Error("Shader allocation failed");
  gl.shaderSource(s, src);
  gl.compileShader(s);
  if (!gl.getShaderParameter(s, gl.COMPILE_STATUS)) throw new Error(gl.getShaderInfoLog(s) ?? "Shader compile failed");
  return s;
}

export function createProgram(gl: WebGL2RenderingContext, vs: string, fs: string): Program {
  const program = gl.createProgram();
  if (!program) throw new Error("Program allocation failed");
  const v = compile(gl, gl.VERTEX_SHADER, vs);
  const f = compile(gl, gl.FRAGMENT_SHADER, fs);
  gl.attachShader(program, v);
  gl.attachShader(program, f);
  gl.bindAttribLocation(program, 0, "aPosition");
  gl.linkProgram(program);
  gl.deleteShader(v);
  gl.deleteShader(f);
  if (!gl.getProgramParameter(program, gl.LINK_STATUS)) throw new Error(gl.getProgramInfoLog(program) ?? "Link failed");
  const uniforms: Program["uniforms"] = {};
  const n = gl.getProgramParameter(program, gl.ACTIVE_UNIFORMS) as number;
  for (let i = 0; i < n; i++) {
    const info = gl.getActiveUniform(program, i);
    if (info) uniforms[info.name] = gl.getUniformLocation(program, info.name);
  }
  return { program, uniforms };
}

export function createFBO(gl: WebGL2RenderingContext, w: number, h: number, internal: number, format: number, filter: number): FBO {
  gl.activeTexture(gl.TEXTURE0);
  const texture = gl.createTexture();
  const fbo = gl.createFramebuffer();
  if (!texture || !fbo) throw new Error("Framebuffer allocation failed");
  gl.bindTexture(gl.TEXTURE_2D, texture);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MIN_FILTER, filter);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_MAG_FILTER, filter);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_S, gl.CLAMP_TO_EDGE);
  gl.texParameteri(gl.TEXTURE_2D, gl.TEXTURE_WRAP_T, gl.CLAMP_TO_EDGE);
  gl.texImage2D(gl.TEXTURE_2D, 0, internal, w, h, 0, format, gl.HALF_FLOAT, null);
  gl.bindFramebuffer(gl.FRAMEBUFFER, fbo);
  gl.framebufferTexture2D(gl.FRAMEBUFFER, gl.COLOR_ATTACHMENT0, gl.TEXTURE_2D, texture, 0);
  gl.viewport(0, 0, w, h);
  gl.clear(gl.COLOR_BUFFER_BIT);
  return {
    texture, fbo, width: w, height: h, texelX: 1 / w, texelY: 1 / h,
    attach(id) { gl.activeTexture(gl.TEXTURE0 + id); gl.bindTexture(gl.TEXTURE_2D, texture); return id; },
  };
}

export function createDoubleFBO(gl: WebGL2RenderingContext, w: number, h: number, internal: number, format: number, filter: number): DoubleFBO {
  let a = createFBO(gl, w, h, internal, format, filter);
  let b = createFBO(gl, w, h, internal, format, filter);
  return {
    width: w, height: h, texelX: 1 / w, texelY: 1 / h,
    get read() { return a; }, get write() { return b; },
    swap() { const t = a; a = b; b = t; },
  };
}

export function deleteFBO(gl: WebGL2RenderingContext, f: FBO) {
  gl.deleteTexture(f.texture);
  gl.deleteFramebuffer(f.fbo);
}

/** Grid size for a target resolution, keeping the canvas aspect ratio. */
export function gridSize(gl: WebGL2RenderingContext, resolution: number) {
  const w = gl.drawingBufferWidth, h = gl.drawingBufferHeight;
  const aspect = w > h ? w / h : h / w;
  const min = Math.round(resolution), max = Math.round(resolution * aspect);
  return w > h ? { width: max, height: min } : { width: min, height: max };
}
