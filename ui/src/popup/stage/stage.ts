import { STRIDE } from './mesh';
import type { Mesh } from './mesh';
import { modelOf } from './models';
import type { Model, StageArt } from './models';

export type StageMode = 'case' | 'apart';
export type Stage = {
  el: HTMLCanvasElement;
  setArt: (art: StageArt) => void;
  setMode: (mode: StageMode) => void;
  setDark: (dark: boolean) => void;
  prepare: () => void;
  play: () => void;
  stop: () => void;
};

const WIDTH = 320;
const HEIGHT = 176;
const PX_PER_MM = 2.45;
const COLUMN = 93.3 / PX_PER_MM;
const EYE = 300;
const PITCH = 0.2;
const TURN_MS = 7000;
const LID_OPEN = 1.78;
const LID_DELAY = 240;
const LID_MS = 620;
const APART_DELAY = 1050;
const APART_MS = 1650;
const APART_CASE = 0.62;
const APART_BUD = 1.04;
const APART_Y = -2.5;
const RISE = 15.5;
const SINK = 5;
const START_YAW = -0.42;
const FRONT = -0.15;

const VERTEX = `#version 300 es
in vec3 aPos; in vec3 aNormal; in vec3 aFinish; in vec2 aOcclusion;
uniform mat4 uView, uModel; uniform float uSeated;
out vec3 vPos, vNormal, vFinish; out float vOpen;
void main() {
  vec4 p = uModel * vec4(aPos, 1.0);
  vPos = p.xyz; vNormal = mat3(uModel) * aNormal; vFinish = aFinish;
  vOpen = mix(aOcclusion.x, aOcclusion.y, uSeated);
  gl_Position = uView * p;
}`;

const FRAGMENT = `#version 300 es
precision highp float;
in vec3 vPos, vNormal, vFinish; in float vOpen;
uniform vec3 uEye; uniform vec4 uGlow; uniform float uDark, uFade;
out vec4 color;
float box(vec3 r, vec3 to, float from, float full) { return smoothstep(from, full, dot(r, to)); }
float studio(vec3 r) {
  float v = mix(0.42, 0.86, smoothstep(-0.7, 0.75, r.y));
  v *= mix(1.0, 0.66, smoothstep(0.55, 0.98, abs(r.x)) * (1.0 - smoothstep(0.1, 0.7, r.y)));
  v += 1.5 * box(r, normalize(vec3(-0.55, 0.72, 0.52)), 0.86, 0.95);
  v += 0.75 * box(r, normalize(vec3(0.86, 0.22, 0.42)), 0.93, 0.985);
  return v;
}
void main() {
  vec3 n = normalize(vNormal), v = normalize(uEye - vPos);
  float facing = max(dot(n, v), 0.0), open = clamp(vOpen, 0.0, 1.0);
  float fresnel = 0.04 + 0.96 * pow(1.0 - facing, 5.0);
  float key = pow(max(dot(n, normalize(vec3(-0.5, 0.75, 0.62))) * 0.5 + 0.5, 0.0), 1.7);
  float fill = max(dot(n, normalize(vec3(0.75, 0.1, 0.65))) * 0.5 + 0.5, 0.0);
  float sky = n.y * 0.5 + 0.5;
  float light = (0.30 + 0.16 * sky) * open + 0.50 * key * mix(0.55, 1.0, open) + 0.10 * fill * open;
  vec3 albedo = mix(vec3(0.965, 0.968, 0.975), vec3(0.86, 0.865, 0.88), vFinish.y);
  albedo = mix(albedo, vec3(0.022, 0.023, 0.026), vFinish.x);
  albedo = mix(albedo, vec3(0.34, 0.345, 0.36), vFinish.z);
  float shine = mix(1.0, 0.35, max(vFinish.x, vFinish.y * 0.8));
  vec3 mirror = reflect(-v, n);
  float seen = studio(mirror) * mix(0.25, 1.0, open);
  float strength = mix(fresnel * 0.62, 0.62, vFinish.z) * shine;
  vec3 c = albedo * light * mix(1.1, 0.95, uDark);
  c *= mix(mix(0.74, 0.9, uDark), 1.0, smoothstep(0.0, 0.62, facing));
  c = mix(c, vec3(seen), strength * mix(0.5, 0.75, uDark));
  c += vec3(0.16) * box(mirror, normalize(vec3(-0.55, 0.72, 0.52)), 0.9, 0.97) * shine * open;
  c = mix(c, uGlow.rgb, uGlow.a);
  color = vec4(pow(clamp(c, 0.0, 1.0), vec3(1.0 / 2.2)), 1.0) * uFade;
}`;

const SHADOW_VERTEX = `#version 300 es
in vec3 aPos; uniform mat4 uView, uModel; out vec2 vAt;
void main() { vAt = aPos.xz; gl_Position = uView * uModel * vec4(aPos, 1.0); }`;

const SHADOW_FRAGMENT = `#version 300 es
precision highp float;
in vec2 vAt; uniform float uStrength; out vec4 color;
void main() {
  float d = length(vAt);
  color = vec4(0.0, 0.0, 0.0, uStrength * pow(1.0 - smoothstep(0.0, 1.0, d), 1.6));
}`;

type Matrix = Float32Array;
type Part = { vao: WebGLVertexArrayObject; count: number };
type Scene = { model: Model; base: Part; lid: Part; bud: Part; light: Part };

const { cos, max, min, PI, sin } = Math;
const clamp = (v: number): number => max(0, min(1, v));
const mix = (a: number, b: number, t: number): number => a + (b - a) * t;
const easeInOut = (t: number): number =>
  t < 0.5 ? 4 * t * t * t : 1 - (2 - 2 * t) ** 3 / 2;
const easeLid = (t: number): number => 1 + 2.1 * (t - 1) ** 3 + 1.1 * (t - 1) ** 2;
const turned = (t: number): number => {
  const spin = max(0, t - LID_DELAY - 200);
  const spun = spin < 1000 ? (spin * spin) / 2000 : spin - 500;

  return START_YAW + (spun / TURN_MS) * 2 * PI;
};
const nearAngle = (from: number, to: number): number => {
  const turns = Math.round((to - from) / (2 * PI));

  return to - turns * 2 * PI;
};

const times = (a: Matrix, b: Matrix): Matrix => {
  const out = new Float32Array(16);
  for (let c = 0; c < 4; c++) {
    for (let r = 0; r < 4; r++) {
      out[c * 4 + r] =
        a[r] * b[c * 4] +
        a[4 + r] * b[c * 4 + 1] +
        a[8 + r] * b[c * 4 + 2] +
        a[12 + r] * b[c * 4 + 3];
    }
  }

  return out;
};
const chain = (...m: Matrix[]): Matrix => m.reduce((a, b) => times(a, b));
const move = (x: number, y: number, z: number): Matrix =>
  new Float32Array([1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, x, y, z, 1]);
const size = (x: number, y = x, z = x): Matrix =>
  new Float32Array([x, 0, 0, 0, 0, y, 0, 0, 0, 0, z, 0, 0, 0, 0, 1]);
const turnX = (a: number): Matrix =>
  new Float32Array([
    1, 0, 0, 0, 0, cos(a), sin(a), 0, 0, -sin(a), cos(a), 0, 0, 0, 0, 1,
  ]);
const turnY = (a: number): Matrix =>
  new Float32Array([
    cos(a), 0, -sin(a), 0, 0, 1, 0, 0, sin(a), 0, cos(a), 0, 0, 0, 0, 1,
  ]);
const turnZ = (a: number): Matrix =>
  new Float32Array([
    cos(a), sin(a), 0, 0, -sin(a), cos(a), 0, 0, 0, 0, 1, 0, 0, 0, 0, 1,
  ]);

const lens = (): Matrix => {
  const top = HEIGHT / 2 / PX_PER_MM / EYE;
  const near = EYE - 90;
  const far = EYE + 90;
  const p = new Float32Array(16);
  p[0] = HEIGHT / WIDTH / top;
  p[5] = 1 / top;
  p[10] = (near + far) / (near - far);
  p[11] = -1;
  p[14] = (2 * near * far) / (near - far);

  return p;
};

export const createStage = (onLost: () => void): Stage | null => {
  const el = document.createElement('canvas');
  el.className = 'wp-popup__stage';
  el.setAttribute('role', 'img');
  const gl = el.getContext('webgl2', {
    alpha: true,
    antialias: true,
    premultipliedAlpha: true,
    powerPreference: 'low-power',
  });
  if (!gl) {
    return null;
  }

  const program = (vertex: string, fragment: string): WebGLProgram | null => {
    const p = gl.createProgram();
    for (const [type, source] of [
      [gl.VERTEX_SHADER, vertex],
      [gl.FRAGMENT_SHADER, fragment],
    ] as const) {
      const shader = gl.createShader(type);
      if (!shader) {
        return null;
      }
      gl.shaderSource(shader, source);
      gl.compileShader(shader);
      gl.attachShader(p, shader);
    }
    for (const [i, name] of [
      'aPos',
      'aNormal',
      'aFinish',
      'aOcclusion',
    ].entries()) {
      gl.bindAttribLocation(p, i, name);
    }
    gl.linkProgram(p);

    return gl.getProgramParameter(p, gl.LINK_STATUS) ? p : null;
  };
  const solid = program(VERTEX, FRAGMENT);
  const shade = program(SHADOW_VERTEX, SHADOW_FRAGMENT);
  if (!solid || !shade) {
    return null;
  }
  const at = (
    p: WebGLProgram,
    name: string,
  ): WebGLUniformLocation | null => gl.getUniformLocation(p, name);
  const u = {
    view: at(solid, 'uView'),
    model: at(solid, 'uModel'),
    seated: at(solid, 'uSeated'),
    eye: at(solid, 'uEye'),
    glow: at(solid, 'uGlow'),
    dark: at(solid, 'uDark'),
    fade: at(solid, 'uFade'),
    shadeView: at(shade, 'uView'),
    shadeModel: at(shade, 'uModel'),
    strength: at(shade, 'uStrength'),
  };

  const upload = (mesh: Mesh): Part => {
    const vao = gl.createVertexArray();
    gl.bindVertexArray(vao);
    gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ARRAY_BUFFER, mesh.vertices, gl.STATIC_DRAW);
    let offset = 0;
    for (const [i, floats] of [3, 3, 3, 2].entries()) {
      gl.enableVertexAttribArray(i);
      gl.vertexAttribPointer(i, floats, gl.FLOAT, false, STRIDE * 4, offset);
      offset += floats * 4;
    }
    gl.bindBuffer(gl.ELEMENT_ARRAY_BUFFER, gl.createBuffer());
    gl.bufferData(gl.ELEMENT_ARRAY_BUFFER, mesh.indices, gl.STATIC_DRAW);

    return { vao, count: mesh.indices.length };
  };
  const floor = gl.createVertexArray();
  gl.bindVertexArray(floor);
  gl.bindBuffer(gl.ARRAY_BUFFER, gl.createBuffer());
  gl.bufferData(
    gl.ARRAY_BUFFER,
    new Float32Array([-1, 0, -1, 1, 0, -1, -1, 0, 1, 1, 0, 1]),
    gl.STATIC_DRAW,
  );
  gl.enableVertexAttribArray(0);
  gl.vertexAttribPointer(0, 3, gl.FLOAT, false, 0, 0);

  const scenes = new Map<StageArt, Scene>();
  const view = chain(lens(), move(0, 0, -EYE), turnX(PITCH));
  const eye = [0, sin(PITCH) * EYE, cos(PITCH) * EYE];
  const still = window.matchMedia('(prefers-reduced-motion: reduce)');
  let scene: Scene | null = null;
  let mode: StageMode = 'case';
  let dark = false;
  let frame = 0;
  let fresh = true;
  let playing = false;
  let start = 0;
  let apartAt = Infinity;
  let swing = 0;
  let swingAt = 0;
  let swingMs = 1;

  const part = (
    p: Part,
    model: Matrix,
    seated: number,
    glow: readonly number[] = [0, 0, 0, 0],
  ): void => {
    gl.uniformMatrix4fv(u.model, false, model);
    gl.uniform1f(u.seated, seated);
    gl.uniform4f(u.glow, glow[0], glow[1], glow[2], glow[3]);
    gl.bindVertexArray(p.vao);
    gl.drawElements(gl.TRIANGLES, p.count, gl.UNSIGNED_INT, 0);
  };

  const draw = (t: number): void => {
    if (!scene) {
      return;
    }
    const ratio = min(window.devicePixelRatio || 1, 2);
    const w = Math.round(WIDTH * ratio);
    const h = Math.round(HEIGHT * ratio);
    if (el.width !== w || el.height !== h) {
      el.width = w;
      el.height = h;
    }
    const { model } = scene;

    const s = clamp((t - apartAt) / APART_MS);
    const rise = easeInOut(clamp(s / 0.42));
    const travel = easeInOut(clamp((s - 0.25) / 0.75));
    const close = easeInOut(clamp((s - 0.56) / 0.36));
    const opened = easeLid(clamp((t - LID_DELAY) / LID_MS)) * (1 - close);
    const yaw =
      turned(t) + swing * easeInOut(clamp((t - swingAt) / swingMs || 0));

    const shut = model.half[1];
    const tall = model.half[1] + model.half[2];
    const rest = -(tall - shut) * 0.32;
    const caseScale = mix(1, APART_CASE, travel);
    const caseX = COLUMN * travel;
    const caseY = mix(
      mix(0, rest, clamp(opened)) - SINK * rise,
      APART_Y,
      travel,
    );
    const body = chain(move(caseX, caseY, 0), turnY(yaw), size(caseScale));
    const [pivotY, pivotZ] = model.hinge;
    const cover = chain(
      body,
      move(0, pivotY, pivotZ),
      turnX(-LID_OPEN * opened),
      move(0, -pivotY, -pivotZ),
    );

    const buds = ([-1, 1] as const).map((side) => {
      const sx = model.seat[0] * side * caseScale;
      const sz = model.seat[2] * caseScale;
      const seatX = sx * cos(yaw) + sz * sin(yaw);
      const seatZ = -sx * sin(yaw) + sz * cos(yaw);
      const seatY = rest * clamp(opened + close) + model.seat[1];
      const x = mix(seatX, side < 0 ? -COLUMN : 0, travel);
      const lifted = seatY + RISE * rise;
      const y = mix(lifted, model.budLift * APART_BUD + APART_Y, travel);
      const z = mix(seatZ, 0, travel) + 22 * sin(PI * travel ** 0.8);
      const seatedTurn = yaw + model.seatTurn * side;
      const apartTurn = nearAngle(seatedTurn, yaw - 0.35 * side);
      const turn = mix(seatedTurn, apartTurn, travel);
      const tilt = mix(model.seatTilt, 0.1, travel) * side;

      return {
        x,
        z,
        matrix: chain(
          move(x, y, z),
          turnY(turn),
          turnZ(tilt),
          size(mix(1, APART_BUD, travel)),
          size(-side, 1, 1),
        ),
      };
    });

    gl.viewport(0, 0, w, h);
    gl.clearColor(0, 0, 0, 0);
    gl.clear(gl.COLOR_BUFFER_BIT | gl.DEPTH_BUFFER_BIT);
    gl.enable(gl.BLEND);
    gl.blendFunc(gl.ONE, gl.ONE_MINUS_SRC_ALPHA);

    gl.useProgram(shade);
    gl.disable(gl.DEPTH_TEST);
    gl.uniformMatrix4fv(u.shadeView, false, view);
    gl.bindVertexArray(floor);
    const ground = (
      x: number,
      y: number,
      z: number,
      rx: number,
      rz: number,
      turn: number,
      strength: number,
    ): void => {
      gl.uniformMatrix4fv(
        u.shadeModel,
        false,
        chain(move(x, y, z), turnY(turn), size(rx, 1, rz)),
      );
      gl.uniform1f(u.strength, strength * (dark ? 1.6 : 1));
      gl.drawArrays(gl.TRIANGLE_STRIP, 0, 4);
    };
    ground(
      caseX,
      caseY - shut * caseScale - 1,
      0,
      model.half[0] * 1.25 * caseScale,
      model.half[2] * 1.9 * caseScale,
      yaw,
      0.26,
    );
    for (const bud of buds) {
      ground(bud.x, APART_Y - model.half[1] * 0.78, bud.z, 12, 9, 0, 0.14 * travel);
    }

    gl.useProgram(solid);
    gl.enable(gl.DEPTH_TEST);
    gl.uniformMatrix4fv(u.view, false, view);
    gl.uniform3f(u.eye, eye[0], eye[1], eye[2]);
    gl.uniform1f(u.dark, dark ? 1 : 0);
    gl.uniform1f(u.fade, 1);
    const seated = 1 - rise;
    part(scene.base, body, seated);
    part(scene.lid, cover, 0);
    if (opened > 0.01 || rise > 0) {
      for (const bud of buds) {
        part(scene.bud, bud.matrix, seated);
      }
    }
    const lit = clamp((t - LID_DELAY - 120) / 200);
    part(scene.light, chain(body, move(...model.lightAt)), 0, [
      0.1,
      0.62,
      0.16,
      mix(0.15, 1, lit) * (1 - close * 0.85),
    ]);
  };

  const loop = (now: number): void => {
    if (!playing) {
      return;
    }
    start ||= now;
    if (el.isConnected) {
      draw(now - start);
    }
    frame = requestAnimationFrame(loop);
  };

  const pose = (): void => {
    draw(LID_DELAY + LID_MS + (mode === 'apart' ? APART_MS : 0));
  };

  const stop = (): void => {
    playing = false;
    cancelAnimationFrame(frame);
  };
  el.addEventListener('webglcontextlost', () => {
    stop();
    scene = null;
    onLost();
  });

  return {
    el,
    prepare: () => {
      if (playing) {
        return;
      }
      if (fresh) {
        fresh = false;
        draw(LID_DELAY + LID_MS);
        gl.readPixels(0, 0, 1, 1, gl.RGBA, gl.UNSIGNED_BYTE, new Uint8Array(4));
      }
      draw(0);
    },
    setArt: (art) => {
      let next = scenes.get(art);
      if (!next) {
        const model = modelOf(art);
        next = {
          model,
          base: upload(model.base),
          lid: upload(model.lid),
          bud: upload(model.bud),
          light: upload(model.light),
        };
        scenes.set(art, next);
        fresh = true;
      }
      if (scene !== next) {
        scene = next;
        if (playing && still.matches) {
          pose();
        }
      }
    },
    setMode: (next) => {
      if (next === mode) {
        return;
      }
      mode = next;
      const t = playing && start ? performance.now() - start : 0;
      apartAt = Infinity;
      swing = 0;
      if (mode === 'apart') {
        apartAt = max(APART_DELAY, t);
        if (apartAt === t) {
          const there = turned(t);
          const away = Math.abs(nearAngle(FRONT, there) - FRONT) / PI;
          swingAt = t;
          swingMs = 450 + 650 * away;
          const then = turned(t + swingMs);
          swing = nearAngle(then, FRONT) - then;
          apartAt = t + swingMs * 0.62 * away;
        }
      }
      if (playing && still.matches) {
        pose();
      }
    },
    setDark: (next) => {
      dark = next;
      if (playing && still.matches) {
        pose();
      }
    },
    play: () => {
      stop();
      start = 0;
      swing = 0;
      playing = true;
      if (still.matches) {
        apartAt = mode === 'apart' ? LID_DELAY + LID_MS : Infinity;
        pose();
      } else {
        apartAt = mode === 'apart' ? APART_DELAY : Infinity;
        frame = requestAnimationFrame(loop);
      }
    },
    stop,
  };
};

export const stageArt = (art: string): art is StageArt =>
  art === 'pro' || art === 'airpods4' || art === 'airpods';
