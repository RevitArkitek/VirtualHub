/**
 * Collision against analytic wall segments (metres, glTF space: X right, Y up, Z forward).
 *
 * Why not mesh collision: a real Revit model is hundreds of thousands of triangles. Sweeping a
 * capsule against that every frame will not hold 72 fps on a standalone Quest. Instead the Revit
 * add-in emits one 2D box per wall run, with door openings already cut out, so a whole floor of
 * walls is a few hundred cheap 2D tests behind a spatial hash.
 */

const clamp = (v, a, b) => (v < a ? a : v > b ? b : v);

export class CollisionWorld {
  /**
   * @param {Array} segments [{x1,z1,x2,z2,thickness,y0,y1,solid}]
   * @param {Array} surfaces [{minX,minZ,maxX,maxZ,y}]
   */
  constructor(segments = [], surfaces = [], terrain = [], cellSize = 4) {
    this.segments = [];
    this.surfaces = (surfaces || []).map((s) => {
      // A stair tread is a polygon, a floor slab is a rectangle — and a slab drawn around a
      // stairwell is a rectangle with a hole in it. The hole is not decoration: without it the
      // slab covers the opening, groundAt keeps returning storey level over the stair, and the
      // flight cannot be descended.
      const poly = Array.isArray(s.p) && s.p.length >= 6 ? s.p : null;
      const holes = Array.isArray(s.h)
        ? s.h.filter((h) => Array.isArray(h) && h.length >= 6)
        : null;
      return {
        y: s.y,
        minX: s.minX ?? -Infinity,
        minZ: s.minZ ?? -Infinity,
        maxX: s.maxX ?? Infinity,
        maxZ: s.maxZ ?? Infinity,
        poly,
        holes,
        // a bounding box per hole, so the common case (standing nowhere near a hole) costs four
        // comparisons instead of a polygon walk every frame
        holeBoxes: holes ? holes.map((h) => {
          let minX = Infinity, minZ = Infinity, maxX = -Infinity, maxZ = -Infinity;
          for (let i = 0; i < h.length; i += 2) {
            if (h[i] < minX) minX = h[i];
            if (h[i] > maxX) maxX = h[i];
            if (h[i + 1] < minZ) minZ = h[i + 1];
            if (h[i + 1] > maxZ) maxZ = h[i + 1];
          }
          return [minX, minZ, maxX, maxZ];
        }) : null,
      };
    });

    // Sloped ground. Triangles are indexed into a coarse grid because a site mesh can run to
    // tens of thousands of them and testing all of it every frame would not hold 72 fps.
    this.terrain = [];
    this.terrainGrid = new Map();
    this.terrainCell = 8;
    for (const t of terrain || []) this._addTerrainTriangle(t);

    // Standing surfaces are read every frame by groundAt(), and a model drawn part by part can
    // carry a hundred thousand of them (Winterfell: 99,434 one-block floors). Walking that list
    // linearly is the single most expensive thing this class does, so surfaces are bucketed by
    // plan cell exactly like walls. A surface goes into every cell its rectangle touches, so any
    // point inside it finds it; the few that cover too many cells (a site plate, a slab spanning
    // the model) go in `bigSurfaces`, which is small and scanned every call.
    this.surfaceCell = cellSize;
    this.surfaceGrid = new Map();
    this.bigSurfaces = [];
    this._indexSurfaces();

    this.cellSize = cellSize;
    this.grid = new Map();
    this.stats = { tests: 0, gridCells: 0 };

    // A wall arrives as one barrier per face, so most walls are two boxes a few centimetres to a
    // few tens of centimetres apart. The capsule needs 2 x radii to fit between them, so every such
    // pair is a slot the player is shoved into every frame: on the Winterfell export 31% of the
    // 88,542 runs were the second face of a wall. Collapsing each pair into one barrier of the
    // measured thickness removes the slot without moving the wall.
    const collapsed = collapseFacingPairs(segments);
    this.stats.pairsCollapsed = collapsed.pairs;
    // what the debug overlay should draw: the boxes the engine actually uses, not the raw pairs
    this.collapsedSegments = collapsed.segments;

    for (const s of collapsed.segments) {
      if (s.solid === false) continue;
      const dx = s.x2 - s.x1;
      const dz = s.z2 - s.z1;
      const len = Math.hypot(dx, dz);
      if (len < 1e-4) continue;
      const ux = dx / len, uz = dz / len;
      const seg = {
        cx: s.x1 + dx / 2,
        cz: s.z1 + dz / 2,
        ux, uz,
        // left normal of the wall direction
        nx: -uz, nz: ux,
        halfLen: len / 2,
        halfT: Math.max(s.thickness ?? 0.2, 0.02) / 2,
        y0: s.y0 ?? -1e9,
        y1: s.y1 ?? 1e9,
      };
      // A hair of mitre closes float gaps where two runs meet at a corner. It used to be a full
      // half-thickness, which silently doubled the size of short, thick boxes — fine for long
      // walls, badly wrong for a table or a square column.
      seg.halfLen += 0.01;
      const idx = this.segments.length;
      this.segments.push(seg);
      this._insert(seg, idx);
    }
    this.stats.gridCells = this.grid.size;
  }

  _cellKey(cx, cz) { return cx * 73856093 ^ cz * 19349663; }

  _insert(seg, idx) {
    const r = seg.halfLen + seg.halfT;
    const cs = this.cellSize;
    const x0 = Math.floor((seg.cx - r) / cs), x1 = Math.floor((seg.cx + r) / cs);
    const z0 = Math.floor((seg.cz - r) / cs), z1 = Math.floor((seg.cz + r) / cs);
    for (let cx = x0; cx <= x1; cx++) {
      for (let cz = z0; cz <= z1; cz++) {
        const k = this._cellKey(cx, cz);
        let list = this.grid.get(k);
        if (!list) this.grid.set(k, (list = []));
        list.push(idx);
      }
    }
  }

  _near(x, z) {
    return this.grid.get(this._cellKey(Math.floor(x / this.cellSize), Math.floor(z / this.cellSize))) || EMPTY;
  }

  /**
   * Pushes a vertical capsule out of every wall it overlaps.
   * Mutates `pos` in place and returns true if anything blocked.
   *
   * Each iteration applies only the deepest overlap, then re-tests. Applying every push in turn
   * let one barrier undo another: where two runs overlap the capsule slightly — a corner, the two
   * faces of a wall, the end of one run reaching into the next — each push re-inserted the capsule
   * into the other, and on the shipping Winterfell export the player stayed displaced frame after
   * frame for as long as they stood there (27 of 336 sampled mid-level spots never settled).
   * Deepest-first converges: every iteration removes the worst overlap, so a frame's outcome does
   * not depend on the order the grid happened to list the boxes in.
   * @param {{x:number,z:number}} pos
   * @param {number} radius   player radius, metres
   * @param {number} feetY    bottom of the capsule
   * @param {number} headY    top of the capsule
   */
  resolve(pos, radius, feetY, headY) {
    let blocked = false;
    for (let iter = 0; iter < 4; iter++) {
      const near = this._near(pos.x, pos.z);
      let best = 0, pushX = 0, pushZ = 0;

      for (let i = 0; i < near.length; i++) {
        const s = this.segments[near[i]];
        this.stats.tests++;
        if (s.y0 >= headY || s.y1 <= feetY) continue; // different storey

        const rx = pos.x - s.cx, rz = pos.z - s.cz;
        const u = rx * s.ux + rz * s.uz;
        const v = rx * s.nx + rz * s.nz;

        // already clear on this axis? cheap early out
        if (Math.abs(u) > s.halfLen + radius) continue;
        if (Math.abs(v) > s.halfT + radius) continue;

        const pu = clamp(u, -s.halfLen, s.halfLen);
        const pv = clamp(v, -s.halfT, s.halfT);
        let du = u - pu;
        let dv = v - pv;
        const d2 = du * du + dv * dv;

        if (d2 > radius * radius) continue;

        let dx, dz, mag;
        if (d2 > 1e-10) {
          const d = Math.sqrt(d2);
          mag = radius - d;
          du /= d; dv /= d;
          dx = (s.ux * du + s.nx * dv) * mag;
          dz = (s.uz * du + s.nz * dv) * mag;
        } else {
          // centre is inside the box: escape along the shallower axis
          const penU = s.halfLen + radius - Math.abs(u);
          const penV = s.halfT + radius - Math.abs(v);
          if (penV <= penU) {
            const sign = v >= 0 ? 1 : -1;
            dx = s.nx * sign * penV;
            dz = s.nz * sign * penV;
            mag = penV;
          } else {
            const sign = u >= 0 ? 1 : -1;
            dx = s.ux * sign * penU;
            dz = s.uz * sign * penU;
            mag = penU;
          }
        }
        if (mag > best) { best = mag; pushX = dx; pushZ = dz; }
      }

      if (best === 0) break;
      pos.x += pushX;
      pos.z += pushZ;
      blocked = true;
    }
    return blocked;
  }

  /** Indexes one terrain triangle into the spatial grid. */
  _addTerrainTriangle(t) {
    const tri = {
      ax: t[0], ay: t[1], az: t[2],
      bx: t[3], by: t[4], bz: t[5],
      cx: t[6], cy: t[7], cz: t[8],
    };
    tri.minX = Math.min(tri.ax, tri.bx, tri.cx);
    tri.maxX = Math.max(tri.ax, tri.bx, tri.cx);
    tri.minZ = Math.min(tri.az, tri.bz, tri.cz);
    tri.maxZ = Math.max(tri.az, tri.bz, tri.cz);

    const index = this.terrain.length;
    this.terrain.push(tri);

    const cs = this.terrainCell;
    for (let cx = Math.floor(tri.minX / cs); cx <= Math.floor(tri.maxX / cs); cx++) {
      for (let cz = Math.floor(tri.minZ / cs); cz <= Math.floor(tri.maxZ / cs); cz++) {
        const k = this._cellKey(cx, cz);
        let list = this.terrainGrid.get(k);
        if (!list) this.terrainGrid.set(k, (list = []));
        list.push(index);
      }
    }
  }

  _terrainNear(x, z) {
    return this.terrainGrid.get(this._cellKey(Math.floor(x / this.terrainCell), Math.floor(z / this.terrainCell))) || EMPTY;
  }

  /** Indexes one surface into the plan grid used by groundAt(). */
  _indexSurfaces() {
    const cs = this.surfaceCell;
    const MAX_CELLS = 64;
    for (let i = 0; i < this.surfaces.length; i++) {
      const s = this.surfaces[i];
      if (!Number.isFinite(s.minX) || !Number.isFinite(s.minZ)
          || !Number.isFinite(s.maxX) || !Number.isFinite(s.maxZ)) {
        this.bigSurfaces.push(i);
        continue;
      }
      const x0 = Math.floor(s.minX / cs), x1 = Math.floor(s.maxX / cs);
      const z0 = Math.floor(s.minZ / cs), z1 = Math.floor(s.maxZ / cs);
      if ((x1 - x0 + 1) * (z1 - z0 + 1) > MAX_CELLS) {
        this.bigSurfaces.push(i);
        continue;
      }
      for (let cx = x0; cx <= x1; cx++) {
        for (let cz = z0; cz <= z1; cz++) {
          const k = this._cellKey(cx, cz);
          let list = this.surfaceGrid.get(k);
          if (!list) this.surfaceGrid.set(k, (list = []));
          list.push(i);
        }
      }
    }
  }

  /** Surfaces whose rectangle may contain (x,z): one cell's worth, plus the big ones. */
  _surfacesNear(x, z) {
    const list = this.surfaceGrid.get(
      this._cellKey(Math.floor(x / this.surfaceCell), Math.floor(z / this.surfaceCell)));
    return list || EMPTY;
  }

  /**
   * Highest walkable ground at (x,z) that is no more than `maxStep` above `fromY` and no more
   * than `maxDrop` below it — from slabs and treads (one height each) and from terrain
   * triangles (height interpolated).
   * Returns null when standing over nothing (caller keeps the current height).
   */
  groundAt(x, z, fromY, maxStep = 0.45, maxDrop = 3.0) {
    let best = null;
    const near = this._surfacesNear(x, z);
    for (let i = 0; i < near.length; i++) {
      const s = this.surfaces[near[i]];
      if (x < s.minX || x > s.maxX || z < s.minZ || z > s.maxZ) continue;
      if (s.y > fromY + maxStep) continue;
      if (s.y < fromY - maxDrop) continue;
      if (s.poly && !pointInPolygon(s.poly, x, z)) continue;
      if (s.holes && insideHole(s, x, z)) continue;
      if (best === null || s.y > best) best = s.y;
    }
    for (let i = 0; i < this.bigSurfaces.length; i++) {
      const s = this.surfaces[this.bigSurfaces[i]];
      if (x < s.minX || x > s.maxX || z < s.minZ || z > s.maxZ) continue;
      if (s.y > fromY + maxStep) continue;
      if (s.y < fromY - maxDrop) continue;
      if (s.poly && !pointInPolygon(s.poly, x, z)) continue;
      if (s.holes && insideHole(s, x, z)) continue;
      if (best === null || s.y > best) best = s.y;
    }

    // sloped ground: height varies across the triangle, so interpolate
    const tNear = this._terrainNear(x, z);
    for (let i = 0; i < tNear.length; i++) {
      const h = triangleHeightAt(this.terrain[tNear[i]], x, z);
      if (h === null) continue;
      if (h > fromY + maxStep) continue;
      if (h < fromY - maxDrop) continue;
      if (best === null || h > best) best = h;
    }

    return best;
  }

  /** True when a straight step from a to b is unobstructed (used by teleport). */
  pathClear(ax, az, bx, bz, radius, feetY, headY) {
    const d = Math.hypot(bx - ax, bz - az);
    const steps = Math.max(1, Math.ceil(d / (radius * 0.75)));
    const p = { x: ax, z: az };
    for (let i = 1; i <= steps; i++) {
      p.x = ax + ((bx - ax) * i) / steps;
      p.z = az + ((bz - az) * i) / steps;
      if (this.resolve(p, radius, feetY, headY)) return false;
    }
    return true;
  }
}

const EMPTY = [];

/**
 * Collapses the two faces of one wall into a single barrier.
 *
 * A face-derived export emits one barrier per vertical face, so a 0.3 m wall is two boxes 0.3 m
 * apart with a 0.2 m slot between them — narrower than the 0.40 m a 0.20 m capsule needs. The
 * player can be pushed into that slot and cannot walk out. Two runs are treated as one wall when
 * they are parallel within 5 degrees, face each other across 4-45 cm, share a height range within
 * 5 cm and overlap along their own length; the kept barrier's thickness covers both faces and it
 * is centred between them, so nothing the player can see changes.
 *
 * Returns `{ segments, pairs }` — the merged list and how many pairs found, which the export report
 * and the debug HUD can quote.
 */
function collapseFacingPairs(segments) {
  const list = [];
  for (const s of segments || []) {
    if (s.solid === false) continue;
    const dx = s.x2 - s.x1, dz = s.z2 - s.z1;
    const len = Math.hypot(dx, dz);
    if (len < 1e-4) continue;
    let ux = dx / len, uz = dz / len;
    // canonical direction, so the two faces of one wall read as parallel rather than antiparallel
    if (ux < 0 || (ux === 0 && uz < 0)) { ux = -ux; uz = -uz; }
    list.push({
      s, cx: (s.x1 + s.x2) / 2, cz: (s.z1 + s.z2) / 2, ux, uz,
      nx: -uz, nz: ux, half: len / 2,
      t: Math.max(s.thickness ?? 0.1, 0.02),
      y0: s.y0 ?? -1e9, y1: s.y1 ?? 1e9,
    });
  }

  const CELL = 2;
  const grid = new Map();
  const key = (cx, cz) => (cx * 73856093) ^ (cz * 19349663);
  list.forEach((r, i) => {
    const cx0 = Math.floor(r.cx / CELL), cz0 = Math.floor(r.cz / CELL);
    for (let cx = cx0 - 1; cx <= cx0 + 1; cx++) {
      for (let cz = cz0 - 1; cz <= cz0 + 1; cz++) {
        const k = key(cx, cz);
        let bucket = grid.get(k);
        if (!bucket) grid.set(k, (bucket = []));
        bucket.push(i);
      }
    }
  });

  const taken = new Uint8Array(list.length);
  const out = [];
  let pairs = 0;
  for (let i = 0; i < list.length; i++) {
    if (taken[i]) {
      continue;
    }
    const a = list[i];
    const near = grid.get(key(Math.floor(a.cx / CELL), Math.floor(a.cz / CELL))) || EMPTY;
    let match = -1;
    for (let n = 0; n < near.length; n++) {
      const j = near[n];
      if (j <= i || taken[j]) continue;
      const b = list[j];
      if (Math.abs(a.ux * b.ux + a.uz * b.uz) < Math.cos(Math.PI / 36)) continue;   // > 5 deg off
      if (Math.abs(a.y0 - b.y0) > 0.05 || Math.abs(a.y1 - b.y1) > 0.05) continue;
      const dx = b.cx - a.cx, dz = b.cz - a.cz;
      const across = dx * a.nx + dz * a.nz;
      const gap = Math.abs(across);
      if (gap < 0.04 || gap > 0.45) continue;
      const along = dx * a.ux + dz * a.uz;
      if (Math.abs(along) >= a.half + b.half - 0.05) continue;   // must overlap along the run
      match = j;
      break;
    }
    if (match < 0) { out.push(a.s); continue; }

    const b = list[match];
    taken[i] = taken[match] = 1;
    pairs++;
    const across = (b.cx - a.cx) * a.nx + (b.cz - a.cz) * a.nz;
    const gap = Math.abs(across), sgn = across >= 0 ? 1 : -1;
    const merged = {
      x1: a.s.x1 + a.nx * sgn * gap / 2, z1: a.s.z1 + a.nz * sgn * gap / 2,
      x2: a.s.x2 + a.nx * sgn * gap / 2, z2: a.s.z2 + a.nz * sgn * gap / 2,
      thickness: gap + a.t, y0: a.s.y0, y1: a.s.y1, solid: true,
    };
    // keep the classification fields the debug overlay reads
    if (a.s.sourceId !== undefined) merged.sourceId = a.s.sourceId;
    if (a.s.cls !== undefined) merged.cls = a.s.cls;
    out.push(merged);
  }
  return { segments: out, pairs };
}

/** Point in a flat [x,z,x,z,...] polygon, by crossing number. */
function pointInPolygon(p, x, z) {
  let inside = false;
  const n = p.length / 2;
  for (let i = 0, j = n - 1; i < n; j = i++) {
    const xi = p[i * 2], zi = p[i * 2 + 1];
    const xj = p[j * 2], zj = p[j * 2 + 1];
    if ((zi > z) !== (zj > z) && x < ((xj - xi) * (z - zi)) / (zj - zi) + xi) inside = !inside;
  }
  return inside;
}

/** True when (x,z) falls inside one of a surface's holes — the stairwell of a donut floor. */
function insideHole(s, x, z) {
  const boxes = s.holeBoxes;
  for (let i = 0; i < s.holes.length; i++) {
    const b = boxes[i];
    if (x < b[0] || x > b[2] || z < b[1] || z > b[3]) continue;   // nowhere near this hole
    if (pointInPolygon(s.holes[i], x, z)) return true;
  }
  return false;
}

/**
 * Height of a triangle at (x,z) by barycentric interpolation, or null when the point is outside
 * it. This is what lets a hillside be walked instead of being flattened to one plane.
 */
function triangleHeightAt(t, x, z) {
  if (x < t.minX || x > t.maxX || z < t.minZ || z > t.maxZ) return null;

  const v0x = t.bx - t.ax, v0z = t.bz - t.az;
  const v1x = t.cx - t.ax, v1z = t.cz - t.az;
  const v2x = x - t.ax, v2z = z - t.az;

  const den = v0x * v1z - v1x * v0z;
  if (Math.abs(den) < 1e-12) return null;      // degenerate in plan

  const u = (v2x * v1z - v1x * v2z) / den;
  const v = (v0x * v2z - v2x * v0z) / den;
  if (u < -1e-9 || v < -1e-9 || u + v > 1 + 1e-9) return null;

  return t.ay + u * (t.by - t.ay) + v * (t.cy - t.ay);
}
