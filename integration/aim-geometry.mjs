// Authored ground outlines. Triangles are an internal math/render detail;
// users select the boundary of a region, including concave outlines.
const triangulations = new WeakMap()
// Movement uses the XY footprint at every height. Vertex Z only places the
// ground preview; jumping, crouch-jumping and falling keep native physics.
function cross(a, b, c) { return (b.x-a.x)*(c.y-a.y)-(b.y-a.y)*(c.x-a.x) }
function onSegment(a, b, p) {
  return Math.abs(cross(a,b,p)) < 1e-7 && p.x >= Math.min(a.x,b.x)-1e-7 && p.x <= Math.max(a.x,b.x)+1e-7 && p.y >= Math.min(a.y,b.y)-1e-7 && p.y <= Math.max(a.y,b.y)+1e-7
}
function intersects(a,b,c,d) {
  const u=cross(a,b,c),v=cross(a,b,d),w=cross(c,d,a),x=cross(c,d,b)
  return u*v < 0 && w*x < 0 || onSegment(a,b,c) || onSegment(a,b,d) || onSegment(c,d,a) || onSegment(c,d,b)
}
export function isSimpleAimPolygon(vertices) {
  if (!Array.isArray(vertices) || vertices.length < 3 || vertices.length > 12 || vertices.some(p => !p || ![p.x,p.y,p.z].every(n => Number.isFinite(n) && Math.abs(n) <= 32768))) return false
  let surface=0
  for(let i=0;i<vertices.length;i++) {
    const a=vertices[i],b=vertices[(i+1)%vertices.length]
    if(Math.hypot(a.x-b.x,a.y-b.y)<1) return false
    surface += a.x*b.y-b.x*a.y
    for(let j=i+1;j<vertices.length;j++) {
      if(j===i+1 || i===0 && j===vertices.length-1)continue
      if(intersects(a,b,vertices[j],vertices[(j+1)%vertices.length]))return false
    }
    // A reversal along the previous edge overlaps the boundary.
    const c=vertices[(i+2)%vertices.length]
    if(Math.abs(cross(a,b,c))<1e-7 && (b.x-a.x)*(c.x-b.x)+(b.y-a.y)*(c.y-b.y)<0)return false
  }
  return Math.abs(surface)>=2
}
export function triangulateAimPolygon(vertices) {
  const cached=triangulations.get(vertices)
  if(cached&&cached.xy.length===vertices.length&&cached.xy.every((p,i)=>p[0]===vertices[i].x&&p[1]===vertices[i].y))return cached.triangles
  if(!isSimpleAimPolygon(vertices)) return []
  const sign=Math.sign(vertices.reduce((sum,p,i)=>{const q=vertices[(i+1)%vertices.length];return sum+p.x*q.y-q.x*p.y},0))
  const remaining=vertices.map((_,i)=>i),result=[]
  while(remaining.length>3) {
    let found=false
    for(let i=0;i<remaining.length;i++) {
      const a=remaining[(i+remaining.length-1)%remaining.length],b=remaining[i],c=remaining[(i+1)%remaining.length]
      const turn=sign*cross(vertices[a],vertices[b],vertices[c])
      if(Math.abs(turn)<1e-8){remaining.splice(i,1);found=true;break}
      if(turn<0)continue
      if(remaining.some(k=>k!==a&&k!==b&&k!==c && sign*cross(vertices[a],vertices[b],vertices[k])>=-1e-8 && sign*cross(vertices[b],vertices[c],vertices[k])>=-1e-8 && sign*cross(vertices[c],vertices[a],vertices[k])>=-1e-8))continue
      result.push([a,b,c]);remaining.splice(i,1);found=true;break
    }
    if(!found)return []
  }
  if(remaining.length===3)result.push([...remaining])
  triangulations.set(vertices,{xy:vertices.map(p=>[p.x,p.y]),triangles:result})
  return result
}
function barycentric(a, b, c, point) {
  const d = (b.y - c.y) * (a.x - c.x) + (c.x - b.x) * (a.y - c.y)
  if (Math.abs(d) < 1e-8) return null
  const u = ((b.y - c.y) * (point.x - c.x) + (c.x - b.x) * (point.y - c.y)) / d
  const v = ((c.y - a.y) * (point.x - c.x) + (a.x - c.x) * (point.y - c.y)) / d
  return [u, v, point.z - (u * a.z + v * b.z + (1 - u - v) * c.z)]
}
export function aimAreaHeight(area, point) {
  for (const triangle of triangulateAimPolygon(area.vertices)) {
    const [a,b,c]=triangle.map(i=>area.vertices[i]), weights = barycentric(a,b,c,point)
    if (weights && weights[0] >= -1e-6 && weights[1] >= -1e-6 && weights[0] + weights[1] <= 1 + 1e-6) return point.z - weights[2]
  }
  return null
}
export function isAimPositionAllowed(areas, position) {
  return !areas.length || areas.some(area => aimAreaHeight(area, position) !== null)
}
export function recoverAimPosition(areas, position, grounded = false) {
  if(isAimPositionAllowed(areas,position,grounded))return {...position}
  let nearest=null,score=Infinity
  for(const area of areas)for(const indices of triangulateAimPolygon(area.vertices)) {
    const triangle=indices.map(i=>area.vertices[i]),center={x:triangle.reduce((s,p)=>s+p.x,0)/3,y:triangle.reduce((s,p)=>s+p.y,0)/3}
    for(let i=0;i<3;i++) {
      const a=triangle[i],b=triangle[(i+1)%3],dx=b.x-a.x,dy=b.y-a.y
      const t=Math.max(0,Math.min(1,((position.x-a.x)*dx+(position.y-a.y)*dy)/(dx*dx+dy*dy)))
      const p={x:a.x+dx*t,y:a.y+dy*t,z:position.z}
      const inward=Math.hypot(center.x-p.x,center.y-p.y),skin=Math.min(.25,inward)
      if(inward>1e-8){p.x+=(center.x-p.x)*skin/inward;p.y+=(center.y-p.y)*skin/inward}
      if(aimAreaHeight(area,p)===null)continue
      const distance=Math.hypot(p.x-position.x,p.y-position.y)
      if(distance<score){nearest=p;score=distance}
    }
  }
  return nearest
}
export function constrainAimMovement(areas, previous, requested, grounded = true) {
  if (!areas.length) return { position: { ...requested }, blocked: false }
  // Use the same containment rule for both clipping and the next frame.
  // A small inward skin keeps float32 engine origins off an ambiguous edge.
  if (Math.hypot(requested.x-previous.x,requested.y-previous.y,requested.z-previous.z)<1e-7 && isAimPositionAllowed(areas,requested,grounded)) return {position:{...requested},blocked:false}
  const intervals = []
  for (const area of areas) for (const indices of triangulateAimPolygon(area.vertices)) {
    const [p,q,r]=indices.map(i=>area.vertices[i]),a=barycentric(p,q,r,previous),b=barycentric(p,q,r,requested)
    if (!a || !b) continue
    let lo = 0, hi = 1
    const clip = (start, end) => {
      const delta = end - start
      if (Math.abs(delta) < 1e-10) { if (start < 0) hi = -1; return }
      const t = -start / delta
      if (delta > 0) lo = Math.max(lo, t); else hi = Math.min(hi, t)
    }
    clip(a[0] + 1e-6, b[0] + 1e-6); clip(a[1] + 1e-6, b[1] + 1e-6)
    clip(1 + 1e-6 - a[0] - a[1], 1 + 1e-6 - b[0] - b[1])
    if (lo <= hi) intervals.push([lo, hi])
  }
  intervals.sort((a, b) => a[0] - b[0])
  let safe = 0
  for (const [lo, hi] of intervals) { if (lo > safe + 1e-8) break; safe = Math.max(safe, hi) }
  safe = Math.min(1, safe)
  let blocked = safe < 1 - 1e-8
  const distance=Math.hypot(requested.x-previous.x,requested.y-previous.y)
  if(blocked&&distance>1e-8)safe=Math.max(0,safe-.25/distance)
  let position={x:previous.x+(requested.x-previous.x)*safe,y:previous.y+(requested.y-previous.y)*safe,z:requested.z}
  if(!isAimPositionAllowed(areas,position,grounded)) {
    position=recoverAimPosition(areas,position,grounded)??{...previous}
    blocked=true
  }
  return { position, blocked }
}
