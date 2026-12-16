var hr=Object.defineProperty;var pr=(e,t,n)=>t in e?hr(e,t,{enumerable:!0,configurable:!0,writable:!0,value:n}):e[t]=n;var Zt=(e,t,n)=>pr(e,typeof t!="symbol"?t+"":t,n);import{r as h,R as wt,j as l,i as vr,b as zn,u as mr,a as gr,A as qt,m as On}from"./index-WiMcFVnQ.js";import{v as Ln,ad as xr,$ as Qt,ae as Tt,af as Te,ag as Sr,a4 as Ft,ah as Fn,V as te,S as ue,ai as Jt,aj as en,J as V,M as Hn,ak as xe,al as yr,am as br,ab as O,y as Se,an as Er,_ as Mt,u as ft,a6 as me,ao as Ht,a5 as Fe,ap as wr,l as ge,p as H,aq as vt,ar as Tr,as as Mr,F as Gn,W as ae,L as ze,at as _r,au as qe,av as _e,aw as Gt,g as kn,ax as Qe,d as tn,O as Rr,ay as Ce,D as De,az as Br,N as Ee,aA as _,aB as jn,T as Wn,aC as Ar,aD as Ur,Z as kt,a1 as Oe,H as Cr,aE as Dr,w as Pr,aF as Nr,aG as Ir,aH as zr,ac as Or,aI as Lr,C as Fr,a3 as Hr,a9 as Gr,aa as kr}from"./constants-CvfwhxiP.js";let Ae;function jr(){var e;if(Ae!==void 0)return Ae;try{let t;const n=document.createElement("canvas");return Ae=!!(window.WebGL2RenderingContext&&(t=n.getContext("webgl2"))),t&&((e=t.getExtension("WEBGL_lose_context"))==null||e.loseContext()),Ae}catch{return Ae=!1}}const Vn=Ln>=125?"uv1":"uv2",nn=new Ft,We=new te;class jt extends xr{constructor(){super(),this.isLineSegmentsGeometry=!0,this.type="LineSegmentsGeometry";const t=[-1,2,0,1,2,0,-1,1,0,1,1,0,-1,0,0,1,0,0,-1,-1,0,1,-1,0],n=[-1,2,1,2,-1,1,1,1,-1,-1,1,-1,-1,-2,1,-2],r=[0,2,1,2,3,1,2,4,3,4,5,3,4,6,5,6,7,5];this.setIndex(r),this.setAttribute("position",new Qt(t,3)),this.setAttribute("uv",new Qt(n,2))}applyMatrix4(t){const n=this.attributes.instanceStart,r=this.attributes.instanceEnd;return n!==void 0&&(n.applyMatrix4(t),r.applyMatrix4(t),n.needsUpdate=!0),this.boundingBox!==null&&this.computeBoundingBox(),this.boundingSphere!==null&&this.computeBoundingSphere(),this}setPositions(t){let n;t instanceof Float32Array?n=t:Array.isArray(t)&&(n=new Float32Array(t));const r=new Tt(n,6,1);return this.setAttribute("instanceStart",new Te(r,3,0)),this.setAttribute("instanceEnd",new Te(r,3,3)),this.computeBoundingBox(),this.computeBoundingSphere(),this}setColors(t,n=3){let r;t instanceof Float32Array?r=t:Array.isArray(t)&&(r=new Float32Array(t));const s=new Tt(r,n*2,1);return this.setAttribute("instanceColorStart",new Te(s,n,0)),this.setAttribute("instanceColorEnd",new Te(s,n,n)),this}fromWireframeGeometry(t){return this.setPositions(t.attributes.position.array),this}fromEdgesGeometry(t){return this.setPositions(t.attributes.position.array),this}fromMesh(t){return this.fromWireframeGeometry(new Sr(t.geometry)),this}fromLineSegments(t){const n=t.geometry;return this.setPositions(n.attributes.position.array),this}computeBoundingBox(){this.boundingBox===null&&(this.boundingBox=new Ft);const t=this.attributes.instanceStart,n=this.attributes.instanceEnd;t!==void 0&&n!==void 0&&(this.boundingBox.setFromBufferAttribute(t),nn.setFromBufferAttribute(n),this.boundingBox.union(nn))}computeBoundingSphere(){this.boundingSphere===null&&(this.boundingSphere=new Fn),this.boundingBox===null&&this.computeBoundingBox();const t=this.attributes.instanceStart,n=this.attributes.instanceEnd;if(t!==void 0&&n!==void 0){const r=this.boundingSphere.center;this.boundingBox.getCenter(r);let s=0;for(let i=0,a=t.count;i<a;i++)We.fromBufferAttribute(t,i),s=Math.max(s,r.distanceToSquared(We)),We.fromBufferAttribute(n,i),s=Math.max(s,r.distanceToSquared(We));this.boundingSphere.radius=Math.sqrt(s),isNaN(this.boundingSphere.radius)&&console.error("THREE.LineSegmentsGeometry.computeBoundingSphere(): Computed radius is NaN. The instanced position data is likely to have NaN values.",this)}}toJSON(){}applyMatrix(t){return console.warn("THREE.LineSegmentsGeometry: applyMatrix() has been renamed to applyMatrix4()."),this.applyMatrix4(t)}}class $n extends jt{constructor(){super(),this.isLineGeometry=!0,this.type="LineGeometry"}setPositions(t){const n=t.length-3,r=new Float32Array(2*n);for(let s=0;s<n;s+=3)r[2*s]=t[s],r[2*s+1]=t[s+1],r[2*s+2]=t[s+2],r[2*s+3]=t[s+3],r[2*s+4]=t[s+4],r[2*s+5]=t[s+5];return super.setPositions(r),this}setColors(t,n=3){const r=t.length-n,s=new Float32Array(2*r);if(n===3)for(let i=0;i<r;i+=n)s[2*i]=t[i],s[2*i+1]=t[i+1],s[2*i+2]=t[i+2],s[2*i+3]=t[i+3],s[2*i+4]=t[i+4],s[2*i+5]=t[i+5];else for(let i=0;i<r;i+=n)s[2*i]=t[i],s[2*i+1]=t[i+1],s[2*i+2]=t[i+2],s[2*i+3]=t[i+3],s[2*i+4]=t[i+4],s[2*i+5]=t[i+5],s[2*i+6]=t[i+6],s[2*i+7]=t[i+7];return super.setColors(s,n),this}fromLine(t){const n=t.geometry;return this.setPositions(n.attributes.position.array),this}}class Wt extends ue{constructor(t){super({type:"LineMaterial",uniforms:Jt.clone(Jt.merge([en.common,en.fog,{worldUnits:{value:1},linewidth:{value:1},resolution:{value:new V(1,1)},dashOffset:{value:0},dashScale:{value:1},dashSize:{value:1},gapSize:{value:1}}])),vertexShader:`
				#include <common>
				#include <fog_pars_vertex>
				#include <logdepthbuf_pars_vertex>
				#include <clipping_planes_pars_vertex>

				uniform float linewidth;
				uniform vec2 resolution;

				attribute vec3 instanceStart;
				attribute vec3 instanceEnd;

				#ifdef USE_COLOR
					#ifdef USE_LINE_COLOR_ALPHA
						varying vec4 vLineColor;
						attribute vec4 instanceColorStart;
						attribute vec4 instanceColorEnd;
					#else
						varying vec3 vLineColor;
						attribute vec3 instanceColorStart;
						attribute vec3 instanceColorEnd;
					#endif
				#endif

				#ifdef WORLD_UNITS

					varying vec4 worldPos;
					varying vec3 worldStart;
					varying vec3 worldEnd;

					#ifdef USE_DASH

						varying vec2 vUv;

					#endif

				#else

					varying vec2 vUv;

				#endif

				#ifdef USE_DASH

					uniform float dashScale;
					attribute float instanceDistanceStart;
					attribute float instanceDistanceEnd;
					varying float vLineDistance;

				#endif

				void trimSegment( const in vec4 start, inout vec4 end ) {

					// trim end segment so it terminates between the camera plane and the near plane

					// conservative estimate of the near plane
					float a = projectionMatrix[ 2 ][ 2 ]; // 3nd entry in 3th column
					float b = projectionMatrix[ 3 ][ 2 ]; // 3nd entry in 4th column
					float nearEstimate = - 0.5 * b / a;

					float alpha = ( nearEstimate - start.z ) / ( end.z - start.z );

					end.xyz = mix( start.xyz, end.xyz, alpha );

				}

				void main() {

					#ifdef USE_COLOR

						vLineColor = ( position.y < 0.5 ) ? instanceColorStart : instanceColorEnd;

					#endif

					#ifdef USE_DASH

						vLineDistance = ( position.y < 0.5 ) ? dashScale * instanceDistanceStart : dashScale * instanceDistanceEnd;
						vUv = uv;

					#endif

					float aspect = resolution.x / resolution.y;

					// camera space
					vec4 start = modelViewMatrix * vec4( instanceStart, 1.0 );
					vec4 end = modelViewMatrix * vec4( instanceEnd, 1.0 );

					#ifdef WORLD_UNITS

						worldStart = start.xyz;
						worldEnd = end.xyz;

					#else

						vUv = uv;

					#endif

					// special case for perspective projection, and segments that terminate either in, or behind, the camera plane
					// clearly the gpu firmware has a way of addressing this issue when projecting into ndc space
					// but we need to perform ndc-space calculations in the shader, so we must address this issue directly
					// perhaps there is a more elegant solution -- WestLangley

					bool perspective = ( projectionMatrix[ 2 ][ 3 ] == - 1.0 ); // 4th entry in the 3rd column

					if ( perspective ) {

						if ( start.z < 0.0 && end.z >= 0.0 ) {

							trimSegment( start, end );

						} else if ( end.z < 0.0 && start.z >= 0.0 ) {

							trimSegment( end, start );

						}

					}

					// clip space
					vec4 clipStart = projectionMatrix * start;
					vec4 clipEnd = projectionMatrix * end;

					// ndc space
					vec3 ndcStart = clipStart.xyz / clipStart.w;
					vec3 ndcEnd = clipEnd.xyz / clipEnd.w;

					// direction
					vec2 dir = ndcEnd.xy - ndcStart.xy;

					// account for clip-space aspect ratio
					dir.x *= aspect;
					dir = normalize( dir );

					#ifdef WORLD_UNITS

						// get the offset direction as perpendicular to the view vector
						vec3 worldDir = normalize( end.xyz - start.xyz );
						vec3 offset;
						if ( position.y < 0.5 ) {

							offset = normalize( cross( start.xyz, worldDir ) );

						} else {

							offset = normalize( cross( end.xyz, worldDir ) );

						}

						// sign flip
						if ( position.x < 0.0 ) offset *= - 1.0;

						float forwardOffset = dot( worldDir, vec3( 0.0, 0.0, 1.0 ) );

						// don't extend the line if we're rendering dashes because we
						// won't be rendering the endcaps
						#ifndef USE_DASH

							// extend the line bounds to encompass  endcaps
							start.xyz += - worldDir * linewidth * 0.5;
							end.xyz += worldDir * linewidth * 0.5;

							// shift the position of the quad so it hugs the forward edge of the line
							offset.xy -= dir * forwardOffset;
							offset.z += 0.5;

						#endif

						// endcaps
						if ( position.y > 1.0 || position.y < 0.0 ) {

							offset.xy += dir * 2.0 * forwardOffset;

						}

						// adjust for linewidth
						offset *= linewidth * 0.5;

						// set the world position
						worldPos = ( position.y < 0.5 ) ? start : end;
						worldPos.xyz += offset;

						// project the worldpos
						vec4 clip = projectionMatrix * worldPos;

						// shift the depth of the projected points so the line
						// segments overlap neatly
						vec3 clipPose = ( position.y < 0.5 ) ? ndcStart : ndcEnd;
						clip.z = clipPose.z * clip.w;

					#else

						vec2 offset = vec2( dir.y, - dir.x );
						// undo aspect ratio adjustment
						dir.x /= aspect;
						offset.x /= aspect;

						// sign flip
						if ( position.x < 0.0 ) offset *= - 1.0;

						// endcaps
						if ( position.y < 0.0 ) {

							offset += - dir;

						} else if ( position.y > 1.0 ) {

							offset += dir;

						}

						// adjust for linewidth
						offset *= linewidth;

						// adjust for clip-space to screen-space conversion // maybe resolution should be based on viewport ...
						offset /= resolution.y;

						// select end
						vec4 clip = ( position.y < 0.5 ) ? clipStart : clipEnd;

						// back to clip space
						offset *= clip.w;

						clip.xy += offset;

					#endif

					gl_Position = clip;

					vec4 mvPosition = ( position.y < 0.5 ) ? start : end; // this is an approximation

					#include <logdepthbuf_vertex>
					#include <clipping_planes_vertex>
					#include <fog_vertex>

				}
			`,fragmentShader:`
				uniform vec3 diffuse;
				uniform float opacity;
				uniform float linewidth;

				#ifdef USE_DASH

					uniform float dashOffset;
					uniform float dashSize;
					uniform float gapSize;

				#endif

				varying float vLineDistance;

				#ifdef WORLD_UNITS

					varying vec4 worldPos;
					varying vec3 worldStart;
					varying vec3 worldEnd;

					#ifdef USE_DASH

						varying vec2 vUv;

					#endif

				#else

					varying vec2 vUv;

				#endif

				#include <common>
				#include <fog_pars_fragment>
				#include <logdepthbuf_pars_fragment>
				#include <clipping_planes_pars_fragment>

				#ifdef USE_COLOR
					#ifdef USE_LINE_COLOR_ALPHA
						varying vec4 vLineColor;
					#else
						varying vec3 vLineColor;
					#endif
				#endif

				vec2 closestLineToLine(vec3 p1, vec3 p2, vec3 p3, vec3 p4) {

					float mua;
					float mub;

					vec3 p13 = p1 - p3;
					vec3 p43 = p4 - p3;

					vec3 p21 = p2 - p1;

					float d1343 = dot( p13, p43 );
					float d4321 = dot( p43, p21 );
					float d1321 = dot( p13, p21 );
					float d4343 = dot( p43, p43 );
					float d2121 = dot( p21, p21 );

					float denom = d2121 * d4343 - d4321 * d4321;

					float numer = d1343 * d4321 - d1321 * d4343;

					mua = numer / denom;
					mua = clamp( mua, 0.0, 1.0 );
					mub = ( d1343 + d4321 * ( mua ) ) / d4343;
					mub = clamp( mub, 0.0, 1.0 );

					return vec2( mua, mub );

				}

				void main() {

					#include <clipping_planes_fragment>

					#ifdef USE_DASH

						if ( vUv.y < - 1.0 || vUv.y > 1.0 ) discard; // discard endcaps

						if ( mod( vLineDistance + dashOffset, dashSize + gapSize ) > dashSize ) discard; // todo - FIX

					#endif

					float alpha = opacity;

					#ifdef WORLD_UNITS

						// Find the closest points on the view ray and the line segment
						vec3 rayEnd = normalize( worldPos.xyz ) * 1e5;
						vec3 lineDir = worldEnd - worldStart;
						vec2 params = closestLineToLine( worldStart, worldEnd, vec3( 0.0, 0.0, 0.0 ), rayEnd );

						vec3 p1 = worldStart + lineDir * params.x;
						vec3 p2 = rayEnd * params.y;
						vec3 delta = p1 - p2;
						float len = length( delta );
						float norm = len / linewidth;

						#ifndef USE_DASH

							#ifdef USE_ALPHA_TO_COVERAGE

								float dnorm = fwidth( norm );
								alpha = 1.0 - smoothstep( 0.5 - dnorm, 0.5 + dnorm, norm );

							#else

								if ( norm > 0.5 ) {

									discard;

								}

							#endif

						#endif

					#else

						#ifdef USE_ALPHA_TO_COVERAGE

							// artifacts appear on some hardware if a derivative is taken within a conditional
							float a = vUv.x;
							float b = ( vUv.y > 0.0 ) ? vUv.y - 1.0 : vUv.y + 1.0;
							float len2 = a * a + b * b;
							float dlen = fwidth( len2 );

							if ( abs( vUv.y ) > 1.0 ) {

								alpha = 1.0 - smoothstep( 1.0 - dlen, 1.0 + dlen, len2 );

							}

						#else

							if ( abs( vUv.y ) > 1.0 ) {

								float a = vUv.x;
								float b = ( vUv.y > 0.0 ) ? vUv.y - 1.0 : vUv.y + 1.0;
								float len2 = a * a + b * b;

								if ( len2 > 1.0 ) discard;

							}

						#endif

					#endif

					vec4 diffuseColor = vec4( diffuse, alpha );
					#ifdef USE_COLOR
						#ifdef USE_LINE_COLOR_ALPHA
							diffuseColor *= vLineColor;
						#else
							diffuseColor.rgb *= vLineColor;
						#endif
					#endif

					#include <logdepthbuf_fragment>

					gl_FragColor = diffuseColor;

					#include <tonemapping_fragment>
					#include <${Ln>=154?"colorspace_fragment":"encodings_fragment"}>
					#include <fog_fragment>
					#include <premultiplied_alpha_fragment>

				}
			`,clipping:!0}),this.isLineMaterial=!0,this.onBeforeCompile=function(){this.transparent?this.defines.USE_LINE_COLOR_ALPHA="1":delete this.defines.USE_LINE_COLOR_ALPHA},Object.defineProperties(this,{color:{enumerable:!0,get:function(){return this.uniforms.diffuse.value},set:function(n){this.uniforms.diffuse.value=n}},worldUnits:{enumerable:!0,get:function(){return"WORLD_UNITS"in this.defines},set:function(n){n===!0?this.defines.WORLD_UNITS="":delete this.defines.WORLD_UNITS}},linewidth:{enumerable:!0,get:function(){return this.uniforms.linewidth.value},set:function(n){this.uniforms.linewidth.value=n}},dashed:{enumerable:!0,get:function(){return"USE_DASH"in this.defines},set(n){!!n!="USE_DASH"in this.defines&&(this.needsUpdate=!0),n===!0?this.defines.USE_DASH="":delete this.defines.USE_DASH}},dashScale:{enumerable:!0,get:function(){return this.uniforms.dashScale.value},set:function(n){this.uniforms.dashScale.value=n}},dashSize:{enumerable:!0,get:function(){return this.uniforms.dashSize.value},set:function(n){this.uniforms.dashSize.value=n}},dashOffset:{enumerable:!0,get:function(){return this.uniforms.dashOffset.value},set:function(n){this.uniforms.dashOffset.value=n}},gapSize:{enumerable:!0,get:function(){return this.uniforms.gapSize.value},set:function(n){this.uniforms.gapSize.value=n}},opacity:{enumerable:!0,get:function(){return this.uniforms.opacity.value},set:function(n){this.uniforms.opacity.value=n}},resolution:{enumerable:!0,get:function(){return this.uniforms.resolution.value},set:function(n){this.uniforms.resolution.value.copy(n)}},alphaToCoverage:{enumerable:!0,get:function(){return"USE_ALPHA_TO_COVERAGE"in this.defines},set:function(n){!!n!="USE_ALPHA_TO_COVERAGE"in this.defines&&(this.needsUpdate=!0),n===!0?(this.defines.USE_ALPHA_TO_COVERAGE="",this.extensions.derivatives=!0):(delete this.defines.USE_ALPHA_TO_COVERAGE,this.extensions.derivatives=!1)}}}),this.setValues(t)}}const mt=new xe,rn=new te,sn=new te,$=new xe,X=new xe,oe=new xe,gt=new te,xt=new br,K=new yr,an=new te,Ve=new Ft,$e=new Fn,le=new xe;let ce,be;function on(e,t,n){return le.set(0,0,-t,1).applyMatrix4(e.projectionMatrix),le.multiplyScalar(1/le.w),le.x=be/n.width,le.y=be/n.height,le.applyMatrix4(e.projectionMatrixInverse),le.multiplyScalar(1/le.w),Math.abs(Math.max(le.x,le.y))}function Wr(e,t){const n=e.matrixWorld,r=e.geometry,s=r.attributes.instanceStart,i=r.attributes.instanceEnd,a=Math.min(r.instanceCount,s.count);for(let o=0,c=a;o<c;o++){K.start.fromBufferAttribute(s,o),K.end.fromBufferAttribute(i,o),K.applyMatrix4(n);const u=new te,d=new te;ce.distanceSqToSegment(K.start,K.end,d,u),d.distanceTo(u)<be*.5&&t.push({point:d,pointOnLine:u,distance:ce.origin.distanceTo(d),object:e,face:null,faceIndex:o,uv:null,[Vn]:null})}}function Vr(e,t,n){const r=t.projectionMatrix,i=e.material.resolution,a=e.matrixWorld,o=e.geometry,c=o.attributes.instanceStart,u=o.attributes.instanceEnd,d=Math.min(o.instanceCount,c.count),f=-t.near;ce.at(1,oe),oe.w=1,oe.applyMatrix4(t.matrixWorldInverse),oe.applyMatrix4(r),oe.multiplyScalar(1/oe.w),oe.x*=i.x/2,oe.y*=i.y/2,oe.z=0,gt.copy(oe),xt.multiplyMatrices(t.matrixWorldInverse,a);for(let v=0,m=d;v<m;v++){if($.fromBufferAttribute(c,v),X.fromBufferAttribute(u,v),$.w=1,X.w=1,$.applyMatrix4(xt),X.applyMatrix4(xt),$.z>f&&X.z>f)continue;if($.z>f){const p=$.z-X.z,x=($.z-f)/p;$.lerp(X,x)}else if(X.z>f){const p=X.z-$.z,x=(X.z-f)/p;X.lerp($,x)}$.applyMatrix4(r),X.applyMatrix4(r),$.multiplyScalar(1/$.w),X.multiplyScalar(1/X.w),$.x*=i.x/2,$.y*=i.y/2,X.x*=i.x/2,X.y*=i.y/2,K.start.copy($),K.start.z=0,K.end.copy(X),K.end.z=0;const w=K.closestPointToPointParameter(gt,!0);K.at(w,an);const U=O.lerp($.z,X.z,w),R=U>=-1&&U<=1,b=gt.distanceTo(an)<be*.5;if(R&&b){K.start.fromBufferAttribute(c,v),K.end.fromBufferAttribute(u,v),K.start.applyMatrix4(a),K.end.applyMatrix4(a);const p=new te,x=new te;ce.distanceSqToSegment(K.start,K.end,x,p),n.push({point:x,pointOnLine:p,distance:ce.origin.distanceTo(x),object:e,face:null,faceIndex:v,uv:null,[Vn]:null})}}}class Xn extends Hn{constructor(t=new jt,n=new Wt({color:Math.random()*16777215})){super(t,n),this.isLineSegments2=!0,this.type="LineSegments2"}computeLineDistances(){const t=this.geometry,n=t.attributes.instanceStart,r=t.attributes.instanceEnd,s=new Float32Array(2*n.count);for(let a=0,o=0,c=n.count;a<c;a++,o+=2)rn.fromBufferAttribute(n,a),sn.fromBufferAttribute(r,a),s[o]=o===0?0:s[o-1],s[o+1]=s[o]+rn.distanceTo(sn);const i=new Tt(s,2,1);return t.setAttribute("instanceDistanceStart",new Te(i,1,0)),t.setAttribute("instanceDistanceEnd",new Te(i,1,1)),this}raycast(t,n){const r=this.material.worldUnits,s=t.camera;s===null&&!r&&console.error('LineSegments2: "Raycaster.camera" needs to be set in order to raycast against LineSegments2 while worldUnits is set to false.');const i=t.params.Line2!==void 0&&t.params.Line2.threshold||0;ce=t.ray;const a=this.matrixWorld,o=this.geometry,c=this.material;be=c.linewidth+i,o.boundingSphere===null&&o.computeBoundingSphere(),$e.copy(o.boundingSphere).applyMatrix4(a);let u;if(r)u=be*.5;else{const f=Math.max(s.near,$e.distanceToPoint(ce.origin));u=on(s,f,c.resolution)}if($e.radius+=u,ce.intersectsSphere($e)===!1)return;o.boundingBox===null&&o.computeBoundingBox(),Ve.copy(o.boundingBox).applyMatrix4(a);let d;if(r)d=be*.5;else{const f=Math.max(s.near,Ve.distanceToPoint(ce.origin));d=on(s,f,c.resolution)}Ve.expandByScalar(d),ce.intersectsBox(Ve)!==!1&&(r?Wr(this,n):Vr(this,s,n))}onBeforeRender(t){const n=this.material.uniforms;n&&n.resolution&&(t.getViewport(mt),this.material.uniforms.resolution.value.set(mt.z,mt.w))}}class $r extends Xn{constructor(t=new $n,n=new Wt({color:Math.random()*16777215})){super(t,n),this.isLine2=!0,this.type="Line2"}}const Xr=h.forwardRef(function({children:t,follow:n=!0,lockX:r=!1,lockY:s=!1,lockZ:i=!1,...a},o){const c=h.useRef(null),u=h.useRef(null),d=new Er;return Se(({camera:f})=>{if(!n||!u.current)return;const v=c.current.rotation.clone();u.current.updateMatrix(),u.current.updateWorldMatrix(!1,!1),u.current.getWorldQuaternion(d),f.getWorldQuaternion(c.current.quaternion).premultiply(d.invert()),r&&(c.current.rotation.x=v.x),s&&(c.current.rotation.y=v.y),i&&(c.current.rotation.z=v.z)}),h.useImperativeHandle(o,()=>u.current,[]),h.createElement("group",Mt({ref:u},a),h.createElement("group",{ref:c},t))}),Kr=h.forwardRef(function({points:t,color:n=16777215,vertexColors:r,linewidth:s,lineWidth:i,segments:a,dashed:o,...c},u){var d,f;const v=ft(R=>R.size),m=h.useMemo(()=>a?new Xn:new $r,[a]),[E]=h.useState(()=>new Wt),w=(r==null||(d=r[0])==null?void 0:d.length)===4?4:3,U=h.useMemo(()=>{const R=a?new jt:new $n,b=t.map(p=>{const x=Array.isArray(p);return p instanceof te||p instanceof xe?[p.x,p.y,p.z]:p instanceof V?[p.x,p.y,0]:x&&p.length===3?[p[0],p[1],p[2]]:x&&p.length===2?[p[0],p[1],0]:p});if(R.setPositions(b.flat()),r){n=16777215;const p=r.map(x=>x instanceof me?x.toArray():x);R.setColors(p.flat(),w)}return R},[t,a,r,w]);return h.useLayoutEffect(()=>{m.computeLineDistances()},[t,m]),h.useLayoutEffect(()=>{o?E.defines.USE_DASH="":delete E.defines.USE_DASH,E.needsUpdate=!0},[o,E]),h.useEffect(()=>()=>{U.dispose(),E.dispose()},[U]),h.createElement("primitive",Mt({object:m,ref:u},c),h.createElement("primitive",{object:U,attach:"geometry"}),h.createElement("primitive",Mt({object:E,attach:"material",color:n,vertexColors:!!r,resolution:[v.width,v.height],linewidth:(f=s??i)!==null&&f!==void 0?f:1,dashed:o,transparent:w===4},c)))}),Yr=()=>parseInt(Ht.replace(/\D+/g,"")),Zr=Yr();class qr extends ue{constructor(){super({uniforms:{time:{value:0},fade:{value:1}},vertexShader:`
      uniform float time;
      attribute float size;
      varying vec3 vColor;
      void main() {
        vColor = color;
        vec4 mvPosition = modelViewMatrix * vec4(position, 0.5);
        gl_PointSize = size * (30.0 / -mvPosition.z) * (3.0 + sin(time + 100.0));
        gl_Position = projectionMatrix * mvPosition;
      }`,fragmentShader:`
      uniform sampler2D pointTexture;
      uniform float fade;
      varying vec3 vColor;
      void main() {
        float opacity = 1.0;
        if (fade == 1.0) {
          float d = distance(gl_PointCoord, vec2(0.5, 0.5));
          opacity = 1.0 / (1.0 + exp(16.0 * (d - 0.25)));
        }
        gl_FragColor = vec4(vColor, opacity);

        #include <tonemapping_fragment>
	      #include <${Zr>=154?"colorspace_fragment":"encodings_fragment"}>
      }`})}}const Qr=e=>new te().setFromSpherical(new wr(e,Math.acos(1-Math.random()*2),Math.random()*2*Math.PI)),Jr=h.forwardRef(({radius:e=100,depth:t=50,count:n=5e3,saturation:r=0,factor:s=4,fade:i=!1,speed:a=1},o)=>{const c=h.useRef(),[u,d,f]=h.useMemo(()=>{const m=[],E=[],w=Array.from({length:n},()=>(.5+.5*Math.random())*s),U=new me;let R=e+t;const b=t/n;for(let p=0;p<n;p++)R-=b*Math.random(),m.push(...Qr(R).toArray()),U.setHSL(p/n,r,.9),E.push(U.r,U.g,U.b);return[new Float32Array(m),new Float32Array(E),new Float32Array(w)]},[n,t,s,e,r]);Se(m=>c.current&&(c.current.uniforms.time.value=m.clock.elapsedTime*a));const[v]=h.useState(()=>new qr);return h.createElement("points",{ref:o},h.createElement("bufferGeometry",null,h.createElement("bufferAttribute",{attach:"attributes-position",args:[u,3]}),h.createElement("bufferAttribute",{attach:"attributes-color",args:[d,3]}),h.createElement("bufferAttribute",{attach:"attributes-size",args:[f,1]})),h.createElement("primitive",{ref:c,object:v,attach:"material",blending:Fe,"uniforms-fade-value":i,depthWrite:!1,transparent:!0,vertexColors:!0}))});/**
 * postprocessing v6.39.6 build Sun Nov 01 2026
 * https://github.com/pmndrs/postprocessing
 * Copyright 2015-2026 Raoul van Rüschen
 * @license Zlib
 */var es=(()=>{const e=new Float32Array([-1,-1,0,3,-1,0,-1,3,0]),t=new Float32Array([0,0,2,0,0,2]),n=new kt;return n.setAttribute("position",new Oe(e,3)),n.setAttribute("uv",new Oe(t,2)),n})(),ne=class _t{static get fullscreenGeometry(){return es}constructor(t="Pass",n=new tn,r=new Rr){this.name=t,this.renderer=null,this.scene=n,this.camera=r,this.screen=null,this.rtt=!0,this.needsSwap=!0,this.needsDepthBlit=!1,this.needsDepthTexture=!1,this.enabled=!0}get renderToScreen(){return!this.rtt}set renderToScreen(t){if(this.rtt===t){const n=this.fullscreenMaterial;n!==null&&(n.needsUpdate=!0),this.rtt=!t}}set mainScene(t){}set mainCamera(t){}setRenderer(t){this.renderer=t}isEnabled(){return this.enabled}setEnabled(t){this.enabled=t}get fullscreenMaterial(){return this.screen!==null?this.screen.material:null}set fullscreenMaterial(t){let n=this.screen;n!==null?n.material=t:(n=new Hn(_t.fullscreenGeometry,t),n.frustumCulled=!1,this.scene===null&&(this.scene=new tn),this.scene.add(n),this.screen=n)}getFullscreenMaterial(){return this.fullscreenMaterial}setFullscreenMaterial(t){this.fullscreenMaterial=t}getDepthTexture(){return null}setDepthTexture(t,n=_e){}render(t,n,r,s,i){throw new Error("Render method not implemented!")}setSize(t,n){}initialize(t,n,r){}dispose(){for(const t of Object.keys(this)){const n=this[t];(n instanceof ae||n instanceof jn||n instanceof Wn||n instanceof _t)&&this[t].dispose()}this.fullscreenMaterial!==null&&this.fullscreenMaterial.dispose()}},ts=class extends ne{constructor(){super("ClearMaskPass",null,null),this.needsSwap=!1}render(e,t,n,r,s){const i=e.state.buffers.stencil;i.setLocked(!1),i.setTest(!1)}},ns=`#ifdef COLOR_WRITE
#include <common>
#include <dithering_pars_fragment>
#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;
#else
uniform lowp sampler2D inputBuffer;
#endif
#endif
#ifdef DEPTH_WRITE
#include <packing>
#ifdef GL_FRAGMENT_PRECISION_HIGH
uniform highp sampler2D depthBuffer;
#else
uniform mediump sampler2D depthBuffer;
#endif
float readDepth(const in vec2 uv){
#if DEPTH_PACKING == 3201
return unpackRGBAToDepth(texture2D(depthBuffer,uv));
#else
return texture2D(depthBuffer,uv).r;
#endif
}
#endif
#ifdef USE_WEIGHTS
uniform vec4 channelWeights;
#endif
uniform float opacity;varying vec2 vUv;void main(){
#ifdef COLOR_WRITE
vec4 texel=texture2D(inputBuffer,vUv);
#ifdef USE_WEIGHTS
texel*=channelWeights;
#endif
gl_FragColor=opacity*texel;
#ifdef COLOR_SPACE_CONVERSION
#include <colorspace_fragment>
#endif
#include <dithering_fragment>
#else
gl_FragColor=vec4(0.0);
#endif
#ifdef DEPTH_WRITE
gl_FragDepth=readDepth(vUv);
#endif
}`,Kn="varying vec2 vUv;void main(){vUv=position.xy*0.5+0.5;gl_Position=vec4(position.xy,1.0,1.0);}",Yn=class extends ue{constructor(){super({name:"CopyMaterial",defines:{COLOR_SPACE_CONVERSION:"1",DEPTH_PACKING:"0",COLOR_WRITE:"1"},uniforms:{inputBuffer:new _(null),depthBuffer:new _(null),channelWeights:new _(null),opacity:new _(1)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:ns,vertexShader:Kn}),this.depthFunc=Ur}get inputBuffer(){return this.uniforms.inputBuffer.value}set inputBuffer(e){const t=e!==null;this.colorWrite!==t&&(t?this.defines.COLOR_WRITE=!0:delete this.defines.COLOR_WRITE,this.colorWrite=t,this.needsUpdate=!0),this.uniforms.inputBuffer.value=e}get depthBuffer(){return this.uniforms.depthBuffer.value}set depthBuffer(e){const t=e!==null;this.depthWrite!==t&&(t?this.defines.DEPTH_WRITE=!0:delete this.defines.DEPTH_WRITE,this.depthTest=t,this.depthWrite=t,this.needsUpdate=!0),this.uniforms.depthBuffer.value=e}set depthPacking(e){this.defines.DEPTH_PACKING=e.toFixed(0),this.needsUpdate=!0}get colorSpaceConversion(){return this.defines.COLOR_SPACE_CONVERSION!==void 0}set colorSpaceConversion(e){this.colorSpaceConversion!==e&&(e?this.defines.COLOR_SPACE_CONVERSION=!0:delete this.defines.COLOR_SPACE_CONVERSION,this.needsUpdate=!0)}get channelWeights(){return this.uniforms.channelWeights.value}set channelWeights(e){e!==null?(this.defines.USE_WEIGHTS="1",this.uniforms.channelWeights.value=e):delete this.defines.USE_WEIGHTS,this.needsUpdate=!0}setInputBuffer(e){this.uniforms.inputBuffer.value=e}getOpacity(e){return this.uniforms.opacity.value}setOpacity(e){this.uniforms.opacity.value=e}},rs=class extends ne{constructor(e,t=!0){super("CopyPass"),this.fullscreenMaterial=new Yn,this.needsSwap=!1,this.renderTarget=e,e===void 0&&(this.renderTarget=new ae(1,1,{minFilter:ze,magFilter:ze,stencilBuffer:!1,depthBuffer:!1}),this.renderTarget.texture.name="CopyPass.Target"),this.autoResize=t}get resize(){return this.autoResize}set resize(e){this.autoResize=e}get texture(){return this.renderTarget.texture}getTexture(){return this.renderTarget.texture}setAutoResizeEnabled(e){this.autoResize=e}render(e,t,n,r,s){this.fullscreenMaterial.inputBuffer=t.texture,e.setRenderTarget(this.renderToScreen?null:this.renderTarget),e.render(this.scene,this.camera)}setSize(e,t){this.autoResize&&this.renderTarget.setSize(e,t)}initialize(e,t,n){n!==void 0&&(this.renderTarget.texture.type=n,n!==ge?this.fullscreenMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1":e!==null&&e.outputColorSpace===H&&(this.renderTarget.texture.colorSpace=H))}},ln=new me,Zn=class extends ne{constructor(e=!0,t=!0,n=!1){super("ClearPass",null,null),this.needsSwap=!1,this.color=e,this.depth=t,this.stencil=n,this.overrideClearColor=null,this.overrideClearAlpha=-1}setClearFlags(e,t,n){this.color=e,this.depth=t,this.stencil=n}getOverrideClearColor(){return this.overrideClearColor}setOverrideClearColor(e){this.overrideClearColor=e}getOverrideClearAlpha(){return this.overrideClearAlpha}setOverrideClearAlpha(e){this.overrideClearAlpha=e}render(e,t,n,r,s){const i=this.overrideClearColor,a=this.overrideClearAlpha,o=e.getClearAlpha(),c=i!==null,u=a>=0;c?(e.getClearColor(ln),e.setClearColor(i,u?a:o)):u&&e.setClearAlpha(a),e.setRenderTarget(this.renderToScreen?null:t),e.clear(this.color,this.depth,this.stencil),c?e.setClearColor(ln,o):u&&e.setClearAlpha(o)}},ss=class extends ne{constructor(e,t){super("MaskPass",e,t),this.needsSwap=!1,this.clearPass=new Zn(!1,!1,!0),this.inverse=!1}set mainScene(e){this.scene=e}set mainCamera(e){this.camera=e}get inverted(){return this.inverse}set inverted(e){this.inverse=e}get clear(){return this.clearPass.enabled}set clear(e){this.clearPass.enabled=e}getClearPass(){return this.clearPass}isInverted(){return this.inverted}setInverted(e){this.inverted=e}render(e,t,n,r,s){const i=e.getContext(),a=e.state.buffers,o=this.scene,c=this.camera,u=this.clearPass,d=this.inverted?0:1,f=1-d;a.color.setMask(!1),a.depth.setMask(!1),a.color.setLocked(!0),a.depth.setLocked(!0),a.stencil.setTest(!0),a.stencil.setOp(i.REPLACE,i.REPLACE,i.REPLACE),a.stencil.setFunc(i.ALWAYS,d,4294967295),a.stencil.setClear(f),a.stencil.setLocked(!0),this.clearPass.enabled&&(this.renderToScreen?u.render(e,null):(u.render(e,t),u.render(e,n))),this.renderToScreen?(e.setRenderTarget(null),e.render(o,c)):(e.setRenderTarget(t),e.render(o,c),e.setRenderTarget(n),e.render(o,c)),a.color.setLocked(!1),a.depth.setLocked(!1),a.stencil.setLocked(!1),a.stencil.setFunc(i.EQUAL,1,4294967295),a.stencil.setOp(i.KEEP,i.KEEP,i.KEEP),a.stencil.setLocked(!0)}};function is(e,t){const n=e.getContext();if(t<=0||typeof n.renderbufferStorageMultisample!="function")return 0;const r=n.getParameter(n.MAX_SAMPLES),s=Math.min(t,r);if(s<=0)return 0;const i=n.getParameter(n.RENDERBUFFER_BINDING),a=n.createRenderbuffer();try{return n.bindRenderbuffer(n.RENDERBUFFER,a),n.renderbufferStorageMultisample(n.RENDERBUFFER,s,n.RGBA8,1,1),s}catch{return 0}finally{n.bindRenderbuffer(n.RENDERBUFFER,i),n.deleteRenderbuffer(a)}}var St=1/1e3,as=1e3,os=class{constructor(){this.startTime=performance.now(),this.previousTime=0,this.currentTime=0,this._delta=0,this._elapsed=0,this._fixedDelta=1e3/60,this.timescale=1,this.useFixedDelta=!1,this._autoReset=!1}get autoReset(){return this._autoReset}set autoReset(e){typeof document<"u"&&document.hidden!==void 0&&(e?document.addEventListener("visibilitychange",this):document.removeEventListener("visibilitychange",this),this._autoReset=e)}get delta(){return this._delta*St}get fixedDelta(){return this._fixedDelta*St}set fixedDelta(e){this._fixedDelta=e*as}get elapsed(){return this._elapsed*St}update(e){this.useFixedDelta?this._delta=this.fixedDelta:(this.previousTime=this.currentTime,this.currentTime=(e!==void 0?e:performance.now())-this.startTime,this._delta=this.currentTime-this.previousTime),this._delta*=this.timescale,this._elapsed+=this._delta}reset(){this._delta=0,this._elapsed=0,this.currentTime=performance.now()-this.startTime}getDelta(){return this.delta}getElapsed(){return this.elapsed}handleEvent(e){document.hidden||(this.currentTime=performance.now()-this.startTime)}dispose(){this.autoReset=!1}},ls=class{constructor(t=null,{depthBuffer:n=!0,stencilBuffer:r=!1,multisampling:s=0,frameBufferType:i=ge}={}){this.renderer=null,this.inputBuffer=this.createBuffer(n,r,i,s),this.outputBuffer=this.inputBuffer.clone(),this.copyPass=new rs,this.depthRenderTarget=null,this.passes=[],this.timer=new os,this.autoRenderToScreen=!0,this.setRenderer(t)}get stableDepthTexture(){return this.depthRenderTarget===null?null:this.depthRenderTarget.depthTexture}get multisampling(){return this.inputBuffer.samples}set multisampling(t){const n=this.renderer===null?t:is(this.renderer,t);this.multisampling!==n&&(this.inputBuffer.samples=n,this.outputBuffer.samples=n,this.inputBuffer.dispose(),this.outputBuffer.dispose())}getTimer(){return this.timer}getRenderer(){return this.renderer}setRenderer(t){if(this.renderer=t,t!==null){const n=t.getSize(new V),r=t.getContext().getContextAttributes().alpha,s=this.inputBuffer.texture.type;s===ge&&t.outputColorSpace===H&&(this.inputBuffer.texture.colorSpace=H,this.outputBuffer.texture.colorSpace=H,this.inputBuffer.dispose(),this.outputBuffer.dispose());const i=this.multisampling;this.multisampling=i,t.autoClear=!1,this.setSize(n.width,n.height);for(const a of this.passes)a.initialize(t,r,s)}}replaceRenderer(t,n=!0){const r=this.renderer,s=r.domElement.parentNode;return this.setRenderer(t),n&&s!==null&&(s.removeChild(r.domElement),s.appendChild(t.domElement)),r}createDepthTexture(){const t=new vt;t.name="EffectComposer.InputDepth",this.inputBuffer.stencilBuffer?(t.format=Tr,t.type=Mr):t.type=Gn;const n=new vt;n.format=t.format,n.type=t.type,n.name="EffectComposer.OutputDepth";const r=new vt;r.format=t.format,r.type=t.type,r.name="EffectComposer.StableDepth",this.inputBuffer.depthTexture=t,this.outputBuffer.depthTexture=n,this.inputBuffer.dispose(),this.outputBuffer.dispose();const{width:s,height:i}=this.inputBuffer;this.depthRenderTarget=new ae(s,i,{depthBuffer:!0,stencilBuffer:this.inputBuffer.stencilBuffer,depthTexture:r})}blitDepthBuffer(t){const n=this.renderer,r=this.depthRenderTarget,s=n.properties,i=n.getContext();n.setRenderTarget(r);const a=s.get(t).__webglFramebuffer,o=s.get(r).__webglFramebuffer,c=t.stencilBuffer?i.DEPTH_BUFFER_BIT|i.STENCIL_BUFFER_BIT:i.DEPTH_BUFFER_BIT;i.bindFramebuffer(i.READ_FRAMEBUFFER,a),i.bindFramebuffer(i.DRAW_FRAMEBUFFER,o),i.blitFramebuffer(0,0,t.width,t.height,0,0,r.width,r.height,c,i.NEAREST),i.bindFramebuffer(i.READ_FRAMEBUFFER,null),i.bindFramebuffer(i.DRAW_FRAMEBUFFER,null),n.setRenderTarget(null)}deleteDepthTexture(){const t=this.stableDepthTexture;for(const n of this.passes)n.getDepthTexture()===t&&n.setDepthTexture(null);this.depthRenderTarget!==null&&(this.depthRenderTarget.dispose(),this.depthRenderTarget=null),this.inputBuffer.depthTexture!==null&&(this.inputBuffer.depthTexture.dispose(),this.inputBuffer.depthTexture=null),this.outputBuffer.depthTexture!==null&&(this.outputBuffer.depthTexture.dispose(),this.outputBuffer.depthTexture=null)}createBuffer(t,n,r,s){const i=this.renderer,a=i===null?new V:i.getDrawingBufferSize(new V),o=new ae(a.width,a.height,{minFilter:ze,magFilter:ze,samples:s,stencilBuffer:n,depthBuffer:t,type:r});return r===ge&&i!==null&&i.outputColorSpace===H&&(o.texture.colorSpace=H),o.texture.name="EffectComposer.Buffer",o.texture.generateMipmaps=!1,o}setMainScene(t){for(const n of this.passes)n.mainScene=t}setMainCamera(t){for(const n of this.passes)n.mainCamera=t}addPass(t,n){const r=this.passes,s=this.renderer,i=s.getDrawingBufferSize(new V),a=s.getContext().getContextAttributes().alpha,o=this.inputBuffer.texture.type;if(t.renderer=s,t.setSize(i.width,i.height),t.initialize(s,a,o),this.autoRenderToScreen&&(r.length>0&&(r[r.length-1].renderToScreen=!1),t.renderToScreen&&(this.autoRenderToScreen=!1)),n!==void 0?r.splice(n,0,t):r.push(t),this.autoRenderToScreen&&(r[r.length-1].renderToScreen=!0),t.needsDepthTexture||this.depthRenderTarget!==null)if(this.depthRenderTarget===null){this.createDepthTexture();for(const c of r)c.setDepthTexture(this.stableDepthTexture)}else t.setDepthTexture(this.stableDepthTexture)}removePass(t){const n=this.passes,r=n.indexOf(t);if(r!==-1&&n.splice(r,1).length>0){const a=this.stableDepthTexture;if(a!==null){const o=(u,d)=>u||d.needsDepthTexture;n.reduce(o,!1)||(t.getDepthTexture()===a&&t.setDepthTexture(null),this.deleteDepthTexture())}this.autoRenderToScreen&&r===n.length&&(t.renderToScreen=!1,n.length>0&&(n[n.length-1].renderToScreen=!0))}}removeAllPasses(){const t=this.passes;this.deleteDepthTexture(),t.length>0&&(this.autoRenderToScreen&&(t[t.length-1].renderToScreen=!1),this.passes=[])}render(t){const n=this.renderer,r=this.copyPass;let s=this.inputBuffer,i=this.outputBuffer,a,o=!1;t===void 0&&(this.timer.update(),t=this.timer.getDelta());for(const c of this.passes)if(c.enabled){if(c.render(n,s,i,t,o),c.needsDepthBlit&&this.depthRenderTarget!==null&&this.blitDepthBuffer(s),c.needsSwap){if(o){r.renderToScreen=c.renderToScreen;const u=n.getContext(),d=n.state.buffers.stencil;d.setFunc(u.NOTEQUAL,1,4294967295),r.render(n,s,i,t,o),d.setFunc(u.EQUAL,1,4294967295)}a=s,s=i,i=a}c instanceof ss?o=!0:c instanceof ts&&(o=!1)}}setSize(t,n,r){const s=this.renderer,i=s.getSize(new V);(t===void 0||n===void 0)&&(t=i.width,n=i.height),(i.width!==t||i.height!==n)&&s.setSize(t,n,r);const a=s.getDrawingBufferSize(new V);this.inputBuffer.setSize(a.width,a.height),this.outputBuffer.setSize(a.width,a.height),this.depthRenderTarget!==null&&this.depthRenderTarget.setSize(a.width,a.height);for(const o of this.passes)o.setSize(a.width,a.height)}reset(){this.dispose(),this.autoRenderToScreen=!0}dispose(){for(const t of this.passes)t.dispose();this.deleteDepthTexture(),this.inputBuffer.dispose(),this.outputBuffer.dispose(),this.copyPass.dispose(),this.timer.dispose(),this.passes=[],ne.fullscreenGeometry.dispose()}},he={NONE:0,DEPTH:1,CONVOLUTION:2},A={FRAGMENT_HEAD:"FRAGMENT_HEAD",FRAGMENT_MAIN_UV:"FRAGMENT_MAIN_UV",FRAGMENT_MAIN_IMAGE:"FRAGMENT_MAIN_IMAGE",VERTEX_HEAD:"VERTEX_HEAD",VERTEX_MAIN_SUPPORT:"VERTEX_MAIN_SUPPORT"},cs=class{constructor(){this.shaderParts=new Map([[A.FRAGMENT_HEAD,null],[A.FRAGMENT_MAIN_UV,null],[A.FRAGMENT_MAIN_IMAGE,null],[A.VERTEX_HEAD,null],[A.VERTEX_MAIN_SUPPORT,null]]),this.defines=new Map,this.uniforms=new Map,this.blendModes=new Map,this.extensions=new Set,this.attributes=he.NONE,this.varyings=new Set,this.uvTransformation=!1,this.readDepth=!1,this.colorSpace=kn}},yt=!1,cn=class{constructor(e=null){this.originalMaterials=new Map,this.material=null,this.materials=null,this.materialsBackSide=null,this.materialsDoubleSide=null,this.materialsFlatShaded=null,this.materialsFlatShadedBackSide=null,this.materialsFlatShadedDoubleSide=null,this.setMaterial(e),this.meshCount=0,this.replaceMaterial=t=>{if(t.isMesh){let n;if(t.material.flatShading)switch(t.material.side){case De:n=this.materialsFlatShadedDoubleSide;break;case Ce:n=this.materialsFlatShadedBackSide;break;default:n=this.materialsFlatShaded;break}else switch(t.material.side){case De:n=this.materialsDoubleSide;break;case Ce:n=this.materialsBackSide;break;default:n=this.materials;break}this.originalMaterials.set(t,t.material),t.isSkinnedMesh?t.material=n[2]:t.isInstancedMesh?t.material=n[1]:t.material=n[0],++this.meshCount}}}cloneMaterial(e){if(!(e instanceof ue))return e.clone();const t=e.uniforms,n=new Map;for(const s in t){const i=t[s].value;i.isRenderTargetTexture&&(t[s].value=null,n.set(s,i))}const r=e.clone();for(const s of n)t[s[0]].value=s[1],r.uniforms[s[0]].value=s[1];return r}setMaterial(e){if(this.disposeMaterials(),this.material=e,e!==null){const t=this.materials=[this.cloneMaterial(e),this.cloneMaterial(e),this.cloneMaterial(e)];for(const n of t)n.uniforms=Object.assign({},e.uniforms),n.side=Br;t[2].skinning=!0,this.materialsBackSide=t.map(n=>{const r=this.cloneMaterial(n);return r.uniforms=Object.assign({},e.uniforms),r.side=Ce,r}),this.materialsDoubleSide=t.map(n=>{const r=this.cloneMaterial(n);return r.uniforms=Object.assign({},e.uniforms),r.side=De,r}),this.materialsFlatShaded=t.map(n=>{const r=this.cloneMaterial(n);return r.uniforms=Object.assign({},e.uniforms),r.flatShading=!0,r}),this.materialsFlatShadedBackSide=t.map(n=>{const r=this.cloneMaterial(n);return r.uniforms=Object.assign({},e.uniforms),r.flatShading=!0,r.side=Ce,r}),this.materialsFlatShadedDoubleSide=t.map(n=>{const r=this.cloneMaterial(n);return r.uniforms=Object.assign({},e.uniforms),r.flatShading=!0,r.side=De,r})}}render(e,t,n){const r=e.shadowMap.enabled;if(e.shadowMap.enabled=!1,yt){const s=this.originalMaterials;this.meshCount=0,t.traverse(this.replaceMaterial),e.render(t,n);for(const i of s)i[0].material=i[1];this.meshCount!==s.size&&s.clear()}else{const s=t.overrideMaterial;t.overrideMaterial=this.material,e.render(t,n),t.overrideMaterial=s}e.shadowMap.enabled=r}disposeMaterials(){if(this.material!==null){const e=this.materials.concat(this.materialsBackSide).concat(this.materialsDoubleSide).concat(this.materialsFlatShaded).concat(this.materialsFlatShadedBackSide).concat(this.materialsFlatShadedDoubleSide);for(const t of e)t.dispose()}}dispose(){this.originalMaterials.clear(),this.disposeMaterials()}static get workaroundEnabled(){return yt}static set workaroundEnabled(e){yt=e}},ve=-1,Z=class extends Gt{constructor(e=null,t=ve,n=ve,r=1){super(),e!==null&&this.addEventListener("change",()=>e.setSize(this.baseSize.width,this.baseSize.height)),this.baseSize=new V(1,1),this.preferredSize=new V(t,n),this.target=this.preferredSize,this.s=r,this.effectiveSize=new V,this.addEventListener("change",()=>this.updateEffectiveSize()),this.updateEffectiveSize()}updateEffectiveSize(){const e=this.baseSize,t=this.preferredSize,n=this.effectiveSize,r=this.scale;t.width!==ve?n.width=t.width:t.height!==ve?n.width=Math.round(t.height*(e.width/Math.max(e.height,1))):n.width=Math.round(e.width*r),t.height!==ve?n.height=t.height:t.width!==ve?n.height=Math.round(t.width/Math.max(e.width/Math.max(e.height,1),1)):n.height=Math.round(e.height*r)}get width(){return this.effectiveSize.width}set width(e){this.preferredWidth=e}get height(){return this.effectiveSize.height}set height(e){this.preferredHeight=e}getWidth(){return this.width}getHeight(){return this.height}get scale(){return this.s}set scale(e){this.s!==e&&(this.s=e,this.preferredSize.setScalar(ve),this.dispatchEvent({type:"change"}))}getScale(){return this.scale}setScale(e){this.scale=e}get baseWidth(){return this.baseSize.width}set baseWidth(e){this.baseSize.width!==e&&(this.baseSize.width=e,this.dispatchEvent({type:"change"}))}getBaseWidth(){return this.baseWidth}setBaseWidth(e){this.baseWidth=e}get baseHeight(){return this.baseSize.height}set baseHeight(e){this.baseSize.height!==e&&(this.baseSize.height=e,this.dispatchEvent({type:"change"}))}getBaseHeight(){return this.baseHeight}setBaseHeight(e){this.baseHeight=e}setBaseSize(e,t){(this.baseSize.width!==e||this.baseSize.height!==t)&&(this.baseSize.set(e,t),this.dispatchEvent({type:"change"}))}get preferredWidth(){return this.preferredSize.width}set preferredWidth(e){this.preferredSize.width!==e&&(this.preferredSize.width=e,this.dispatchEvent({type:"change"}))}getPreferredWidth(){return this.preferredWidth}setPreferredWidth(e){this.preferredWidth=e}get preferredHeight(){return this.preferredSize.height}set preferredHeight(e){this.preferredSize.height!==e&&(this.preferredSize.height=e,this.dispatchEvent({type:"change"}))}getPreferredHeight(){return this.preferredHeight}setPreferredHeight(e){this.preferredHeight=e}setPreferredSize(e,t){(this.preferredSize.width!==e||this.preferredSize.height!==t)&&(this.preferredSize.set(e,t),this.dispatchEvent({type:"change"}))}copy(e){this.s=e.scale,this.baseSize.set(e.baseWidth,e.baseHeight),this.preferredSize.set(e.preferredWidth,e.preferredHeight),this.dispatchEvent({type:"change"})}static get AUTO_SIZE(){return ve}},M={ADD:0,ALPHA:1,AVERAGE:2,COLOR:3,COLOR_BURN:4,COLOR_DODGE:5,DARKEN:6,DIFFERENCE:7,DIVIDE:8,DST:9,EXCLUSION:10,HARD_LIGHT:11,HARD_MIX:12,HUE:13,INVERT:14,INVERT_RGB:15,LIGHTEN:16,LINEAR_BURN:17,LINEAR_DODGE:18,LINEAR_LIGHT:19,LUMINOSITY:20,MULTIPLY:21,NEGATION:22,NORMAL:23,OVERLAY:24,PIN_LIGHT:25,REFLECT:26,SATURATION:27,SCREEN:28,SOFT_LIGHT:29,SRC:30,SUBTRACT:31,VIVID_LIGHT:32},us="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=dst.rgb+src.rgb;return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ds="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){return mix(dst,src,src.a*opacity);}",fs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=(dst.rgb+src.rgb)*0.5;return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",hs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=RGBToHSL(dst.rgb);vec3 b=RGBToHSL(src.rgb);vec3 c=HSLToRGB(vec3(b.xy,a.z));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ps="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=dst.rgb,b=src.rgb;vec3 c=mix(step(0.0,b)*(1.0-min(vec3(1.0),(1.0-a)/max(b,1e-9))),vec3(1.0),step(1.0,a));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",vs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=dst.rgb,b=src.rgb;vec3 c=step(0.0,a)*mix(min(vec3(1.0),a/max(1.0-b,1e-9)),vec3(1.0),step(1.0,b));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ms="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=min(dst.rgb,src.rgb);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",gs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=abs(dst.rgb-src.rgb);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",xs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=dst.rgb/max(src.rgb,1e-9);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ss="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=dst.rgb+src.rgb-2.0*dst.rgb*src.rgb;return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ys="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=min(dst.rgb,1.0);vec3 b=min(src.rgb,1.0);vec3 c=mix(2.0*a*b,1.0-2.0*(1.0-a)*(1.0-b),step(0.5,b));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",bs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=step(1.0,dst.rgb+src.rgb);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Es="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=RGBToHSL(dst.rgb);vec3 b=RGBToHSL(src.rgb);vec3 c=HSLToRGB(vec3(b.x,a.yz));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ws="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=max(1.0-src.rgb,0.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ts="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=src.rgb*max(1.0-dst.rgb,0.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ms="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=max(dst.rgb,src.rgb);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",_s="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=clamp(src.rgb+dst.rgb-1.0,0.0,1.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Rs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=min(dst.rgb+src.rgb,1.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Bs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=clamp(2.0*src.rgb+dst.rgb-1.0,0.0,1.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",As="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=RGBToHSL(dst.rgb);vec3 b=RGBToHSL(src.rgb);vec3 c=HSLToRGB(vec3(a.xy,b.z));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Us="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=dst.rgb*src.rgb;return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Cs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=max(1.0-abs(1.0-dst.rgb-src.rgb),0.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ds="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){return mix(dst,src,opacity);}",Ps="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=2.0*src.rgb*dst.rgb;vec3 b=1.0-2.0*(1.0-src.rgb)*(1.0-dst.rgb);vec3 c=mix(a,b,step(0.5,dst.rgb));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ns="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 src2=2.0*src.rgb;vec3 c=mix(mix(src2,dst.rgb,step(0.5*dst.rgb,src.rgb)),max(src2-1.0,vec3(0.0)),step(dst.rgb,src2-1.0));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Is="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=min(dst.rgb*dst.rgb/max(1.0-src.rgb,1e-9),1.0);vec3 c=mix(a,src.rgb,step(1.0,src.rgb));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",zs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 a=RGBToHSL(dst.rgb);vec3 b=RGBToHSL(src.rgb);vec3 c=HSLToRGB(vec3(a.x,b.y,a.z));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Os="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=dst.rgb+src.rgb-min(dst.rgb*src.rgb,1.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Ls="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 src2=2.0*src.rgb;vec3 d=dst.rgb+(src2-1.0);vec3 w=step(0.5,src.rgb);vec3 a=dst.rgb-(1.0-src2)*dst.rgb*(1.0-dst.rgb);vec3 b=mix(d*(sqrt(dst.rgb)-dst.rgb),d*dst.rgb*((16.0*dst.rgb-12.0)*dst.rgb+3.0),w*(1.0-step(0.25,dst.rgb)));vec3 c=mix(a,b,w);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Fs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){return src;}",Hs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=max(dst.rgb-src.rgb,0.0);return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",Gs="vec4 blend(const in vec4 dst,const in vec4 src,const in float opacity){vec3 c=mix(max(1.0-min((1.0-dst.rgb)/(2.0*src.rgb),1.0),0.0),min(dst.rgb/(2.0*(1.0-src.rgb)),1.0),step(0.5,src.rgb));return mix(dst,vec4(c,max(dst.a,src.a)),opacity);}",ks=new Map([[M.ADD,us],[M.ALPHA,ds],[M.AVERAGE,fs],[M.COLOR,hs],[M.COLOR_BURN,ps],[M.COLOR_DODGE,vs],[M.DARKEN,ms],[M.DIFFERENCE,gs],[M.DIVIDE,xs],[M.DST,null],[M.EXCLUSION,Ss],[M.HARD_LIGHT,ys],[M.HARD_MIX,bs],[M.HUE,Es],[M.INVERT,ws],[M.INVERT_RGB,Ts],[M.LIGHTEN,Ms],[M.LINEAR_BURN,_s],[M.LINEAR_DODGE,Rs],[M.LINEAR_LIGHT,Bs],[M.LUMINOSITY,As],[M.MULTIPLY,Us],[M.NEGATION,Cs],[M.NORMAL,Ds],[M.OVERLAY,Ps],[M.PIN_LIGHT,Ns],[M.REFLECT,Is],[M.SATURATION,zs],[M.SCREEN,Os],[M.SOFT_LIGHT,Ls],[M.SRC,Fs],[M.SUBTRACT,Hs],[M.VIVID_LIGHT,Gs]]),js=class extends Gt{constructor(e,t=1){super(),this._blendFunction=e,this.opacity=new _(t)}getOpacity(){return this.opacity.value}setOpacity(e){this.opacity.value=e}get blendFunction(){return this._blendFunction}set blendFunction(e){this._blendFunction=e,this.dispatchEvent({type:"change"})}getBlendFunction(){return this.blendFunction}setBlendFunction(e){this.blendFunction=e}getShaderCode(){return ks.get(this.blendFunction)}},Je=class extends Gt{constructor(e,t,{attributes:n=he.NONE,blendFunction:r=M.NORMAL,defines:s=new Map,uniforms:i=new Map,extensions:a=null,vertexShader:o=null}={}){super(),this.name=e,this.renderer=null,this.attributes=n,this.fragmentShader=t,this.vertexShader=o,this.defines=s,this.uniforms=i,this.extensions=a,this.blendMode=new js(r),this.blendMode.addEventListener("change",c=>this.setChanged()),this._inputColorSpace=kn,this._outputColorSpace=Qe}get inputColorSpace(){return this._inputColorSpace}set inputColorSpace(e){this._inputColorSpace=e,this.setChanged()}get outputColorSpace(){return this._outputColorSpace}set outputColorSpace(e){this._outputColorSpace=e,this.setChanged()}set mainScene(e){}set mainCamera(e){}getName(){return this.name}setRenderer(e){this.renderer=e}getDefines(){return this.defines}getUniforms(){return this.uniforms}getExtensions(){return this.extensions}getBlendMode(){return this.blendMode}getAttributes(){return this.attributes}setAttributes(e){this.attributes=e,this.setChanged()}getFragmentShader(){return this.fragmentShader}setFragmentShader(e){this.fragmentShader=e,this.setChanged()}getVertexShader(){return this.vertexShader}setVertexShader(e){this.vertexShader=e,this.setChanged()}setChanged(){this.dispatchEvent({type:"change"})}setDepthTexture(e,t=_e){}update(e,t,n){}setSize(e,t){}initialize(e,t,n){}dispose(){for(const e of Object.keys(this)){const t=this[e];(t instanceof ae||t instanceof jn||t instanceof Wn||t instanceof ne)&&this[e].dispose()}}},Vt={MEDIUM:2,LARGE:3},Ws=`#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;
#else
uniform lowp sampler2D inputBuffer;
#endif
varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;void main(){vec4 sum=texture2D(inputBuffer,vUv0);sum+=texture2D(inputBuffer,vUv1);sum+=texture2D(inputBuffer,vUv2);sum+=texture2D(inputBuffer,vUv3);gl_FragColor=sum*0.25;
#include <colorspace_fragment>
}`,Vs="uniform vec4 texelSize;uniform float kernel;uniform float scale;varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;void main(){vec2 uv=position.xy*0.5+0.5;vec2 dUv=(texelSize.xy*vec2(kernel)+texelSize.zw)*scale;vUv0=vec2(uv.x-dUv.x,uv.y+dUv.y);vUv1=vec2(uv.x+dUv.x,uv.y+dUv.y);vUv2=vec2(uv.x+dUv.x,uv.y-dUv.y);vUv3=vec2(uv.x-dUv.x,uv.y-dUv.y);gl_Position=vec4(position.xy,1.0,1.0);}",$s=[new Float32Array([0,0]),new Float32Array([0,1,1]),new Float32Array([0,1,1,2]),new Float32Array([0,1,2,2,3]),new Float32Array([0,1,2,3,4,4,5]),new Float32Array([0,1,2,3,4,5,7,8,9,10])],Xs=class extends ue{constructor(e=new xe){super({name:"KawaseBlurMaterial",uniforms:{inputBuffer:new _(null),texelSize:new _(new xe),scale:new _(1),kernel:new _(0)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:Ws,vertexShader:Vs}),this.setTexelSize(e.x,e.y),this.kernelSize=Vt.MEDIUM}set inputBuffer(e){this.uniforms.inputBuffer.value=e}setInputBuffer(e){this.inputBuffer=e}get kernelSequence(){return $s[this.kernelSize]}get scale(){return this.uniforms.scale.value}set scale(e){this.uniforms.scale.value=e}getScale(){return this.uniforms.scale.value}setScale(e){this.uniforms.scale.value=e}getKernel(){return null}get kernel(){return this.uniforms.kernel.value}set kernel(e){this.uniforms.kernel.value=e}setKernel(e){this.kernel=e}setTexelSize(e,t){this.uniforms.texelSize.value.set(e,t,e*.5,t*.5)}setSize(e,t){const n=1/e,r=1/t;this.uniforms.texelSize.value.set(n,r,n*.5,r*.5)}},Ks=class extends ne{constructor({kernelSize:e=Vt.MEDIUM,resolutionScale:t=.5,width:n=Z.AUTO_SIZE,height:r=Z.AUTO_SIZE,resolutionX:s=n,resolutionY:i=r}={}){super("KawaseBlurPass"),this.renderTargetA=new ae(1,1,{depthBuffer:!1}),this.renderTargetA.texture.name="Blur.Target.A",this.renderTargetB=this.renderTargetA.clone(),this.renderTargetB.texture.name="Blur.Target.B";const a=this.resolution=new Z(this,s,i,t);a.addEventListener("change",o=>this.setSize(a.baseWidth,a.baseHeight)),this._blurMaterial=new Xs,this._blurMaterial.kernelSize=e,this.copyMaterial=new Yn}getResolution(){return this.resolution}get blurMaterial(){return this._blurMaterial}set blurMaterial(e){this._blurMaterial=e}get dithering(){return this.copyMaterial.dithering}set dithering(e){this.copyMaterial.dithering=e}get kernelSize(){return this.blurMaterial.kernelSize}set kernelSize(e){this.blurMaterial.kernelSize=e}get width(){return this.resolution.width}set width(e){this.resolution.preferredWidth=e}get height(){return this.resolution.height}set height(e){this.resolution.preferredHeight=e}get scale(){return this.blurMaterial.scale}set scale(e){this.blurMaterial.scale=e}getScale(){return this.blurMaterial.scale}setScale(e){this.blurMaterial.scale=e}getKernelSize(){return this.kernelSize}setKernelSize(e){this.kernelSize=e}getResolutionScale(){return this.resolution.scale}setResolutionScale(e){this.resolution.scale=e}render(e,t,n,r,s){const i=this.scene,a=this.camera,o=this.renderTargetA,c=this.renderTargetB,u=this.blurMaterial,d=u.kernelSequence;let f=t;this.fullscreenMaterial=u;for(let v=0,m=d.length;v<m;++v){const E=(v&1)===0?o:c;u.kernel=d[v],u.inputBuffer=f.texture,e.setRenderTarget(E),e.render(i,a),f=E}this.fullscreenMaterial=this.copyMaterial,this.copyMaterial.inputBuffer=f.texture,e.setRenderTarget(this.renderToScreen?null:n),e.render(i,a)}setSize(e,t){const n=this.resolution;n.setBaseSize(e,t);const r=n.width,s=n.height;this.renderTargetA.setSize(r,s),this.renderTargetB.setSize(r,s),this.blurMaterial.setSize(e,t)}initialize(e,t,n){n!==void 0&&(this.renderTargetA.texture.type=n,this.renderTargetB.texture.type=n,n!==ge?(this.blurMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1",this.copyMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1"):e!==null&&e.outputColorSpace===H&&(this.renderTargetA.texture.colorSpace=H,this.renderTargetB.texture.colorSpace=H))}static get AUTO_SIZE(){return Z.AUTO_SIZE}},Ys=`#include <common>
#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;
#else
uniform lowp sampler2D inputBuffer;
#endif
#ifdef RANGE
uniform vec2 range;
#elif defined(THRESHOLD)
uniform float threshold;uniform float smoothing;
#endif
varying vec2 vUv;void main(){vec4 texel=texture2D(inputBuffer,vUv);float l=luminance(texel.rgb);float mask=1.0;
#ifdef RANGE
float low=step(range.x,l);float high=step(l,range.y);mask=low*high;
#elif defined(THRESHOLD)
mask=smoothstep(threshold,threshold+smoothing,l);
#endif
#ifdef COLOR
gl_FragColor=texel*mask;
#else
gl_FragColor=vec4(l*mask);
#endif
}`,Zs=class extends ue{constructor(e=!1,t=null){super({name:"LuminanceMaterial",defines:{THREE_REVISION:Ht.replace(/\D+/g,"")},uniforms:{inputBuffer:new _(null),threshold:new _(0),smoothing:new _(1),range:new _(null)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:Ys,vertexShader:Kn}),this.colorOutput=e,this.luminanceRange=t}set inputBuffer(e){this.uniforms.inputBuffer.value=e}setInputBuffer(e){this.uniforms.inputBuffer.value=e}get threshold(){return this.uniforms.threshold.value}set threshold(e){this.smoothing>0||e>0?this.defines.THRESHOLD="1":delete this.defines.THRESHOLD,this.uniforms.threshold.value=e}getThreshold(){return this.threshold}setThreshold(e){this.threshold=e}get smoothing(){return this.uniforms.smoothing.value}set smoothing(e){this.threshold>0||e>0?this.defines.THRESHOLD="1":delete this.defines.THRESHOLD,this.uniforms.smoothing.value=e}getSmoothingFactor(){return this.smoothing}setSmoothingFactor(e){this.smoothing=e}get useThreshold(){return this.threshold>0||this.smoothing>0}set useThreshold(e){}get colorOutput(){return this.defines.COLOR!==void 0}set colorOutput(e){e?this.defines.COLOR="1":delete this.defines.COLOR,this.needsUpdate=!0}isColorOutputEnabled(e){return this.colorOutput}setColorOutputEnabled(e){this.colorOutput=e}get useRange(){return this.luminanceRange!==null}set useRange(e){this.luminanceRange=null}get luminanceRange(){return this.uniforms.range.value}set luminanceRange(e){e!==null?this.defines.RANGE="1":delete this.defines.RANGE,this.uniforms.range.value=e,this.needsUpdate=!0}getLuminanceRange(){return this.luminanceRange}setLuminanceRange(e){this.luminanceRange=e}},qs=class extends ne{constructor({renderTarget:e,luminanceRange:t,colorOutput:n,resolutionScale:r=1,width:s=Z.AUTO_SIZE,height:i=Z.AUTO_SIZE,resolutionX:a=s,resolutionY:o=i}={}){super("LuminancePass"),this.fullscreenMaterial=new Zs(n,t),this.needsSwap=!1,this.renderTarget=e,this.renderTarget===void 0&&(this.renderTarget=new ae(1,1,{depthBuffer:!1}),this.renderTarget.texture.name="LuminancePass.Target");const c=this.resolution=new Z(this,a,o,r);c.addEventListener("change",u=>this.setSize(c.baseWidth,c.baseHeight))}get texture(){return this.renderTarget.texture}getTexture(){return this.renderTarget.texture}getResolution(){return this.resolution}render(e,t,n,r,s){const i=this.fullscreenMaterial;i.inputBuffer=t.texture,e.setRenderTarget(this.renderToScreen?null:this.renderTarget),e.render(this.scene,this.camera)}setSize(e,t){const n=this.resolution;n.setBaseSize(e,t),this.renderTarget.setSize(n.width,n.height)}initialize(e,t,n){n!==void 0&&n!==ge&&(this.renderTarget.texture.type=n,this.fullscreenMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1")}},Qs=`#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;
#else
uniform lowp sampler2D inputBuffer;
#endif
#define WEIGHT_INNER 0.125
#define WEIGHT_OUTER 0.05556
varying vec2 vUv;varying vec2 vUv00;varying vec2 vUv01;varying vec2 vUv02;varying vec2 vUv03;varying vec2 vUv04;varying vec2 vUv05;varying vec2 vUv06;varying vec2 vUv07;varying vec2 vUv08;varying vec2 vUv09;varying vec2 vUv10;varying vec2 vUv11;float clampToBorder(const in vec2 uv){return float(uv.s>=0.0&&uv.s<=1.0&&uv.t>=0.0&&uv.t<=1.0);}void main(){vec4 c=vec4(0.0);vec4 w=WEIGHT_INNER*vec4(clampToBorder(vUv00),clampToBorder(vUv01),clampToBorder(vUv02),clampToBorder(vUv03));c+=w.x*texture2D(inputBuffer,vUv00);c+=w.y*texture2D(inputBuffer,vUv01);c+=w.z*texture2D(inputBuffer,vUv02);c+=w.w*texture2D(inputBuffer,vUv03);w=WEIGHT_OUTER*vec4(clampToBorder(vUv04),clampToBorder(vUv05),clampToBorder(vUv06),clampToBorder(vUv07));c+=w.x*texture2D(inputBuffer,vUv04);c+=w.y*texture2D(inputBuffer,vUv05);c+=w.z*texture2D(inputBuffer,vUv06);c+=w.w*texture2D(inputBuffer,vUv07);w=WEIGHT_OUTER*vec4(clampToBorder(vUv08),clampToBorder(vUv09),clampToBorder(vUv10),clampToBorder(vUv11));c+=w.x*texture2D(inputBuffer,vUv08);c+=w.y*texture2D(inputBuffer,vUv09);c+=w.z*texture2D(inputBuffer,vUv10);c+=w.w*texture2D(inputBuffer,vUv11);c+=WEIGHT_OUTER*texture2D(inputBuffer,vUv);gl_FragColor=c;
#include <colorspace_fragment>
}`,Js="uniform vec2 texelSize;varying vec2 vUv;varying vec2 vUv00;varying vec2 vUv01;varying vec2 vUv02;varying vec2 vUv03;varying vec2 vUv04;varying vec2 vUv05;varying vec2 vUv06;varying vec2 vUv07;varying vec2 vUv08;varying vec2 vUv09;varying vec2 vUv10;varying vec2 vUv11;void main(){vUv=position.xy*0.5+0.5;vUv00=vUv+texelSize*vec2(-1.0,1.0);vUv01=vUv+texelSize*vec2(1.0,1.0);vUv02=vUv+texelSize*vec2(-1.0,-1.0);vUv03=vUv+texelSize*vec2(1.0,-1.0);vUv04=vUv+texelSize*vec2(-2.0,2.0);vUv05=vUv+texelSize*vec2(0.0,2.0);vUv06=vUv+texelSize*vec2(2.0,2.0);vUv07=vUv+texelSize*vec2(-2.0,0.0);vUv08=vUv+texelSize*vec2(2.0,0.0);vUv09=vUv+texelSize*vec2(-2.0,-2.0);vUv10=vUv+texelSize*vec2(0.0,-2.0);vUv11=vUv+texelSize*vec2(2.0,-2.0);gl_Position=vec4(position.xy,1.0,1.0);}",ei=class extends ue{constructor(){super({name:"DownsamplingMaterial",uniforms:{inputBuffer:new _(null),texelSize:new _(new V)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:Qs,vertexShader:Js})}set inputBuffer(e){this.uniforms.inputBuffer.value=e}setSize(e,t){this.uniforms.texelSize.value.set(1/e,1/t)}},ti=`#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;uniform mediump sampler2D supportBuffer;
#else
uniform lowp sampler2D inputBuffer;uniform lowp sampler2D supportBuffer;
#endif
uniform float radius;varying vec2 vUv;varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;varying vec2 vUv4;varying vec2 vUv5;varying vec2 vUv6;varying vec2 vUv7;void main(){vec4 c=vec4(0.0);c+=texture2D(inputBuffer,vUv0)*0.0625;c+=texture2D(inputBuffer,vUv1)*0.125;c+=texture2D(inputBuffer,vUv2)*0.0625;c+=texture2D(inputBuffer,vUv3)*0.125;c+=texture2D(inputBuffer,vUv)*0.25;c+=texture2D(inputBuffer,vUv4)*0.125;c+=texture2D(inputBuffer,vUv5)*0.0625;c+=texture2D(inputBuffer,vUv6)*0.125;c+=texture2D(inputBuffer,vUv7)*0.0625;vec4 baseColor=texture2D(supportBuffer,vUv);gl_FragColor=mix(baseColor,c,radius);
#include <colorspace_fragment>
}`,ni="uniform vec2 texelSize;varying vec2 vUv;varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;varying vec2 vUv4;varying vec2 vUv5;varying vec2 vUv6;varying vec2 vUv7;void main(){vUv=position.xy*0.5+0.5;vUv0=vUv+texelSize*vec2(-1.0,1.0);vUv1=vUv+texelSize*vec2(0.0,1.0);vUv2=vUv+texelSize*vec2(1.0,1.0);vUv3=vUv+texelSize*vec2(-1.0,0.0);vUv4=vUv+texelSize*vec2(1.0,0.0);vUv5=vUv+texelSize*vec2(-1.0,-1.0);vUv6=vUv+texelSize*vec2(0.0,-1.0);vUv7=vUv+texelSize*vec2(1.0,-1.0);gl_Position=vec4(position.xy,1.0,1.0);}",ri=class extends ue{constructor(){super({name:"UpsamplingMaterial",uniforms:{inputBuffer:new _(null),supportBuffer:new _(null),texelSize:new _(new V),radius:new _(.85)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:ti,vertexShader:ni})}set inputBuffer(e){this.uniforms.inputBuffer.value=e}set supportBuffer(e){this.uniforms.supportBuffer.value=e}get radius(){return this.uniforms.radius.value}set radius(e){this.uniforms.radius.value=e}setSize(e,t){this.uniforms.texelSize.value.set(1/e,1/t)}},si=class extends ne{constructor(){super("MipmapBlurPass"),this.needsSwap=!1,this.renderTarget=new ae(1,1,{depthBuffer:!1}),this.renderTarget.texture.name="Upsampling.Mipmap0",this.downsamplingMipmaps=[],this.upsamplingMipmaps=[],this.downsamplingMaterial=new ei,this.upsamplingMaterial=new ri,this.resolution=new V}get texture(){return this.renderTarget.texture}get levels(){return this.downsamplingMipmaps.length}set levels(e){if(this.levels!==e){const t=this.renderTarget;this.dispose(),this.downsamplingMipmaps=[],this.upsamplingMipmaps=[];for(let n=0;n<e;++n){const r=t.clone();r.texture.name="Downsampling.Mipmap"+n,this.downsamplingMipmaps.push(r)}this.upsamplingMipmaps.push(t);for(let n=1,r=e-1;n<r;++n){const s=t.clone();s.texture.name="Upsampling.Mipmap"+n,this.upsamplingMipmaps.push(s)}this.setSize(this.resolution.x,this.resolution.y)}}get radius(){return this.upsamplingMaterial.radius}set radius(e){this.upsamplingMaterial.radius=e}render(e,t,n,r,s){const{scene:i,camera:a}=this,{downsamplingMaterial:o,upsamplingMaterial:c}=this,{downsamplingMipmaps:u,upsamplingMipmaps:d}=this;let f=t;this.fullscreenMaterial=o;for(let v=0,m=u.length;v<m;++v){const E=u[v];o.setSize(f.width,f.height),o.inputBuffer=f.texture,e.setRenderTarget(E),e.render(i,a),f=E}this.fullscreenMaterial=c;for(let v=d.length-1;v>=0;--v){const m=d[v];c.setSize(f.width,f.height),c.inputBuffer=f.texture,c.supportBuffer=u[v].texture,e.setRenderTarget(m),e.render(i,a),f=m}}setSize(e,t){const n=this.resolution;n.set(e,t);let r=n.width,s=n.height;for(let i=0,a=this.downsamplingMipmaps.length;i<a;++i)r=Math.round(r*.5),s=Math.round(s*.5),this.downsamplingMipmaps[i].setSize(r,s),i<this.upsamplingMipmaps.length&&this.upsamplingMipmaps[i].setSize(r,s)}initialize(e,t,n){if(n!==void 0){const r=this.downsamplingMipmaps.concat(this.upsamplingMipmaps);for(const s of r)s.texture.type=n;if(n!==ge)this.downsamplingMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1",this.upsamplingMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1";else if(e!==null&&e.outputColorSpace===H)for(const s of r)s.texture.colorSpace=H}}dispose(){super.dispose();for(const e of this.downsamplingMipmaps.concat(this.upsamplingMipmaps))e.dispose()}},ii=`#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D map;
#else
uniform lowp sampler2D map;
#endif
uniform float intensity;void mainImage(const in vec4 inputColor,const in vec2 uv,out vec4 outputColor){outputColor=texture2D(map,uv)*intensity;}`,ai=class extends Je{constructor({blendFunction:e=M.SCREEN,luminanceThreshold:t=1,luminanceSmoothing:n=.03,mipmapBlur:r=!0,intensity:s=1,radius:i=.85,levels:a=8,kernelSize:o=Vt.LARGE,resolutionScale:c=.5,width:u=Z.AUTO_SIZE,height:d=Z.AUTO_SIZE,resolutionX:f=u,resolutionY:v=d}={}){super("BloomEffect",ii,{blendFunction:e,uniforms:new Map([["map",new _(null)],["intensity",new _(s)]])}),this.renderTarget=new ae(1,1,{depthBuffer:!1}),this.renderTarget.texture.name="Bloom.Target",this.blurPass=new Ks({kernelSize:o}),this.luminancePass=new qs({colorOutput:!0}),this.luminanceMaterial.threshold=t,this.luminanceMaterial.smoothing=n,this.mipmapBlurPass=new si,this.mipmapBlurPass.enabled=r,this.mipmapBlurPass.radius=i,this.mipmapBlurPass.levels=a,this.uniforms.get("map").value=r?this.mipmapBlurPass.texture:this.renderTarget.texture;const m=this.resolution=new Z(this,f,v,c);m.addEventListener("change",E=>this.setSize(m.baseWidth,m.baseHeight))}get texture(){return this.mipmapBlurPass.enabled?this.mipmapBlurPass.texture:this.renderTarget.texture}getTexture(){return this.texture}getResolution(){return this.resolution}getBlurPass(){return this.blurPass}getLuminancePass(){return this.luminancePass}get luminanceMaterial(){return this.luminancePass.fullscreenMaterial}getLuminanceMaterial(){return this.luminancePass.fullscreenMaterial}get width(){return this.resolution.width}set width(e){this.resolution.preferredWidth=e}get height(){return this.resolution.height}set height(e){this.resolution.preferredHeight=e}get dithering(){return this.blurPass.dithering}set dithering(e){this.blurPass.dithering=e}get kernelSize(){return this.blurPass.kernelSize}set kernelSize(e){this.blurPass.kernelSize=e}get distinction(){return console.warn(this.name,"distinction was removed"),1}set distinction(e){console.warn(this.name,"distinction was removed")}get intensity(){return this.uniforms.get("intensity").value}set intensity(e){this.uniforms.get("intensity").value=e}getIntensity(){return this.intensity}setIntensity(e){this.intensity=e}getResolutionScale(){return this.resolution.scale}setResolutionScale(e){this.resolution.scale=e}update(e,t,n){const r=this.renderTarget,s=this.luminancePass;s.enabled?(s.render(e,t),this.mipmapBlurPass.enabled?this.mipmapBlurPass.render(e,s.renderTarget):this.blurPass.render(e,s.renderTarget,r)):this.mipmapBlurPass.enabled?this.mipmapBlurPass.render(e,t):this.blurPass.render(e,t,r)}setSize(e,t){const n=this.resolution;n.setBaseSize(e,t),this.renderTarget.setSize(n.width,n.height),this.blurPass.resolution.copy(n),this.luminancePass.setSize(e,t),this.mipmapBlurPass.setSize(e,t)}initialize(e,t,n){this.blurPass.initialize(e,t,n),this.luminancePass.initialize(e,t,n),this.mipmapBlurPass.initialize(e,t,n),n!==void 0&&(this.renderTarget.texture.type=n,e!==null&&e.outputColorSpace===H&&(this.renderTarget.texture.colorSpace=H))}},qn=class extends ne{constructor(e,t,n=null){super("RenderPass",e,t),this.needsSwap=!1,this.needsDepthBlit=!0,this.clearPass=new Zn,this.overrideMaterialManager=n===null?null:new cn(n),this.ignoreBackground=!1,this.skipShadowMapUpdate=!1,this.selection=null}set mainScene(e){this.scene=e}set mainCamera(e){this.camera=e}get renderToScreen(){return super.renderToScreen}set renderToScreen(e){super.renderToScreen=e,this.clearPass.renderToScreen=e}get overrideMaterial(){const e=this.overrideMaterialManager;return e!==null?e.material:null}set overrideMaterial(e){const t=this.overrideMaterialManager;e!==null?t!==null?t.setMaterial(e):this.overrideMaterialManager=new cn(e):t!==null&&(t.dispose(),this.overrideMaterialManager=null)}getOverrideMaterial(){return this.overrideMaterial}setOverrideMaterial(e){this.overrideMaterial=e}get clear(){return this.clearPass.enabled}set clear(e){this.clearPass.enabled=e}getSelection(){return this.selection}setSelection(e){this.selection=e}isBackgroundDisabled(){return this.ignoreBackground}setBackgroundDisabled(e){this.ignoreBackground=e}isShadowMapDisabled(){return this.skipShadowMapUpdate}setShadowMapDisabled(e){this.skipShadowMapUpdate=e}getClearPass(){return this.clearPass}render(e,t,n,r,s){const i=this.scene,a=this.camera,o=this.selection,c=a.layers.mask,u=i.background,d=e.shadowMap.autoUpdate,f=this.renderToScreen?null:t;o!==null&&a.layers.set(o.getLayer()),this.skipShadowMapUpdate&&(e.shadowMap.autoUpdate=!1),(this.ignoreBackground||this.clearPass.overrideClearColor!==null)&&(i.background=null),this.clearPass.enabled&&this.clearPass.render(e,t),e.setRenderTarget(f),this.overrideMaterialManager!==null?this.overrideMaterialManager.render(e,i,a):e.render(i,a),a.layers.mask=c,i.background=u,e.shadowMap.autoUpdate=d}},Ue={DEFAULT:0,ESKIL:1},oi=`#include <packing>
#ifdef GL_FRAGMENT_PRECISION_HIGH
uniform highp sampler2D depthBuffer;
#else
uniform mediump sampler2D depthBuffer;
#endif
#ifdef DOWNSAMPLE_NORMALS
uniform lowp sampler2D normalBuffer;
#endif
varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;float readDepth(const in vec2 uv){
#if DEPTH_PACKING == 3201
return unpackRGBAToDepth(texture2D(depthBuffer,uv));
#else
return texture2D(depthBuffer,uv).r;
#endif
}int findBestDepth(const in float samples[4]){float c=(samples[0]+samples[1]+samples[2]+samples[3])*0.25;float distances[4];distances[0]=abs(c-samples[0]);distances[1]=abs(c-samples[1]);distances[2]=abs(c-samples[2]);distances[3]=abs(c-samples[3]);float maxDistance=max(max(distances[0],distances[1]),max(distances[2],distances[3]));int remaining[3];int rejected[3];int i,j,k;for(i=0,j=0,k=0;i<4;++i){if(distances[i]<maxDistance){remaining[j++]=i;}else{rejected[k++]=i;}}for(;j<3;++j){remaining[j]=rejected[--k];}vec3 s=vec3(samples[remaining[0]],samples[remaining[1]],samples[remaining[2]]);c=(s.x+s.y+s.z)/3.0;distances[0]=abs(c-s.x);distances[1]=abs(c-s.y);distances[2]=abs(c-s.z);float minDistance=min(distances[0],min(distances[1],distances[2]));for(i=0;i<3;++i){if(distances[i]==minDistance){break;}}return remaining[i];}void main(){float d[4];d[0]=readDepth(vUv0);d[1]=readDepth(vUv1);d[2]=readDepth(vUv2);d[3]=readDepth(vUv3);int index=findBestDepth(d);
#ifdef DOWNSAMPLE_NORMALS
vec3 n[4];n[0]=texture2D(normalBuffer,vUv0).rgb;n[1]=texture2D(normalBuffer,vUv1).rgb;n[2]=texture2D(normalBuffer,vUv2).rgb;n[3]=texture2D(normalBuffer,vUv3).rgb;
#else
vec3 n[4];n[0]=vec3(0.0);n[1]=vec3(0.0);n[2]=vec3(0.0);n[3]=vec3(0.0);
#endif
gl_FragColor=vec4(n[index],d[index]);}`,li="uniform vec2 texelSize;varying vec2 vUv0;varying vec2 vUv1;varying vec2 vUv2;varying vec2 vUv3;void main(){vec2 uv=position.xy*0.5+0.5;vUv0=uv;vUv1=vec2(uv.x,uv.y+texelSize.y);vUv2=vec2(uv.x+texelSize.x,uv.y);vUv3=uv+texelSize;gl_Position=vec4(position.xy,1.0,1.0);}",ci=class extends ue{constructor(){super({name:"DepthDownsamplingMaterial",defines:{DEPTH_PACKING:"0"},uniforms:{depthBuffer:new _(null),normalBuffer:new _(null),texelSize:new _(new V)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,fragmentShader:oi,vertexShader:li})}set depthBuffer(e){this.uniforms.depthBuffer.value=e}set depthPacking(e){this.defines.DEPTH_PACKING=e.toFixed(0),this.needsUpdate=!0}setDepthBuffer(e,t=_e){this.depthBuffer=e,this.depthPacking=t}set normalBuffer(e){this.uniforms.normalBuffer.value=e,e!==null?this.defines.DOWNSAMPLE_NORMALS="1":delete this.defines.DOWNSAMPLE_NORMALS,this.needsUpdate=!0}setNormalBuffer(e){this.normalBuffer=e}setTexelSize(e,t){this.uniforms.texelSize.value.set(e,t)}setSize(e,t){this.uniforms.texelSize.value.set(1/e,1/t)}},ui=class extends ne{constructor({normalBuffer:e=null,resolutionScale:t=.5,width:n=Z.AUTO_SIZE,height:r=Z.AUTO_SIZE,resolutionX:s=n,resolutionY:i=r}={}){super("DepthDownsamplingPass");const a=new ci;a.normalBuffer=e,this.fullscreenMaterial=a,this.needsDepthTexture=!0,this.needsSwap=!1,this.renderTarget=new ae(1,1,{minFilter:qe,magFilter:qe,depthBuffer:!1,type:Gn}),this.renderTarget.texture.name="DepthDownsamplingPass.Target",this.renderTarget.texture.generateMipmaps=!1;const o=this.resolution=new Z(this,s,i,t);o.addEventListener("change",c=>this.setSize(o.baseWidth,o.baseHeight))}get texture(){return this.renderTarget.texture}getTexture(){return this.renderTarget.texture}getResolution(){return this.resolution}setDepthTexture(e,t=_e){this.fullscreenMaterial.depthBuffer=e,this.fullscreenMaterial.depthPacking=t}render(e,t,n,r,s){e.setRenderTarget(this.renderToScreen?null:this.renderTarget),e.render(this.scene,this.camera)}setSize(e,t){const n=this.resolution;n.setBaseSize(e,t),this.renderTarget.setSize(n.width,n.height),this.fullscreenMaterial.setSize(e,t)}initialize(e,t,n){const r=e.getContext();if(!(r.getExtension("EXT_color_buffer_float")||r.getExtension("EXT_color_buffer_half_float")))throw new Error("Rendering to float texture is not supported.")}},di=`uniform float offset;uniform float darkness;void mainImage(const in vec4 inputColor,const in vec2 uv,out vec4 outputColor){const vec2 center=vec2(0.5);vec3 color=inputColor.rgb;
#if VIGNETTE_TECHNIQUE == 0
float d=distance(uv,center);color*=smoothstep(0.8,offset*0.799,d*(darkness+offset));
#else
vec2 coord=(uv-center)*vec2(offset);color=mix(color,vec3(1.0-darkness),dot(coord,coord));
#endif
outputColor=vec4(color,inputColor.a);}`,fi=class extends Je{constructor({blendFunction:e,eskil:t=!1,technique:n=t?Ue.ESKIL:Ue.DEFAULT,offset:r=.5,darkness:s=.5}={}){super("VignetteEffect",di,{blendFunction:e,defines:new Map([["VIGNETTE_TECHNIQUE",n.toFixed(0)]]),uniforms:new Map([["offset",new _(r)],["darkness",new _(s)]])})}get technique(){return Number(this.defines.get("VIGNETTE_TECHNIQUE"))}set technique(e){this.technique!==e&&(this.defines.set("VIGNETTE_TECHNIQUE",e.toFixed(0)),this.setChanged())}get eskil(){return this.technique===Ue.ESKIL}set eskil(e){this.technique=e?Ue.ESKIL:Ue.DEFAULT}getTechnique(){return this.technique}setTechnique(e){this.technique=e}get offset(){return this.uniforms.get("offset").value}set offset(e){this.uniforms.get("offset").value=e}getOffset(){return this.offset}setOffset(e){this.offset=e}get darkness(){return this.uniforms.get("darkness").value}set darkness(e){this.uniforms.get("darkness").value=e}getDarkness(){return this.darkness}setDarkness(e){this.darkness=e}},hi=`#include <common>
#include <packing>
#include <dithering_pars_fragment>
#define packFloatToRGBA(v) packDepthToRGBA(v)
#define unpackRGBAToFloat(v) unpackRGBAToDepth(v)
#ifdef FRAMEBUFFER_PRECISION_HIGH
uniform mediump sampler2D inputBuffer;
#else
uniform lowp sampler2D inputBuffer;
#endif
#if DEPTH_PACKING == 3201
uniform lowp sampler2D depthBuffer;
#elif defined(GL_FRAGMENT_PRECISION_HIGH)
uniform highp sampler2D depthBuffer;
#else
uniform mediump sampler2D depthBuffer;
#endif
uniform vec2 resolution;uniform vec2 texelSize;uniform float cameraNear;uniform float cameraFar;uniform float aspect;uniform float time;varying vec2 vUv;vec4 sRGBToLinear(const in vec4 value){return vec4(mix(pow(value.rgb*0.9478672986+vec3(0.0521327014),vec3(2.4)),value.rgb*0.0773993808,vec3(lessThanEqual(value.rgb,vec3(0.04045)))),value.a);}float readDepth(const in vec2 uv){
#if DEPTH_PACKING == 3201
float depth=unpackRGBAToDepth(texture2D(depthBuffer,uv));
#else
float depth=texture2D(depthBuffer,uv).r;
#endif
#if defined(USE_LOGARITHMIC_DEPTH_BUFFER) || defined(LOG_DEPTH)
float d=pow(2.0,depth*log2(cameraFar+1.0))-1.0;float a=cameraFar/(cameraFar-cameraNear);float b=cameraFar*cameraNear/(cameraNear-cameraFar);depth=a+b/d;
#elif defined(USE_REVERSED_DEPTH_BUFFER)
depth=1.0-depth;
#endif
return depth;}float getViewZ(const in float depth){
#ifdef PERSPECTIVE_CAMERA
return perspectiveDepthToViewZ(depth,cameraNear,cameraFar);
#else
return orthographicDepthToViewZ(depth,cameraNear,cameraFar);
#endif
}vec3 RGBToHCV(const in vec3 RGB){vec4 P=mix(vec4(RGB.bg,-1.0,2.0/3.0),vec4(RGB.gb,0.0,-1.0/3.0),step(RGB.b,RGB.g));vec4 Q=mix(vec4(P.xyw,RGB.r),vec4(RGB.r,P.yzx),step(P.x,RGB.r));float C=Q.x-min(Q.w,Q.y);float H=abs((Q.w-Q.y)/(6.0*C+EPSILON)+Q.z);return vec3(H,C,Q.x);}vec3 RGBToHSL(const in vec3 RGB){vec3 HCV=RGBToHCV(RGB);float L=HCV.z-HCV.y*0.5;float S=HCV.y/(1.0-abs(L*2.0-1.0)+EPSILON);return vec3(HCV.x,S,L);}vec3 HueToRGB(const in float H){float R=abs(H*6.0-3.0)-1.0;float G=2.0-abs(H*6.0-2.0);float B=2.0-abs(H*6.0-4.0);return clamp(vec3(R,G,B),0.0,1.0);}vec3 HSLToRGB(const in vec3 HSL){vec3 RGB=HueToRGB(HSL.x);float C=(1.0-abs(2.0*HSL.z-1.0))*HSL.y;return(RGB-0.5)*C+HSL.z;}FRAGMENT_HEAD void main(){FRAGMENT_MAIN_UV vec4 color0=texture2D(inputBuffer,UV);vec4 color1=vec4(0.0);FRAGMENT_MAIN_IMAGE color0.a=clamp(color0.a,0.0,1.0);gl_FragColor=color0;
#ifdef ENCODE_OUTPUT
#include <colorspace_fragment>
#endif
#include <dithering_fragment>
}`,pi="uniform vec2 resolution;uniform vec2 texelSize;uniform float cameraNear;uniform float cameraFar;uniform float aspect;uniform float time;varying vec2 vUv;VERTEX_HEAD void main(){vUv=position.xy*0.5+0.5;VERTEX_MAIN_SUPPORT gl_Position=vec4(position.xy,1.0,1.0);}",vi=class extends ue{constructor(e,t,n,r,s=!1){super({name:"EffectMaterial",defines:{THREE_REVISION:Ht.replace(/\D+/g,""),DEPTH_PACKING:"0",ENCODE_OUTPUT:"1"},uniforms:{inputBuffer:new _(null),depthBuffer:new _(null),resolution:new _(new V),texelSize:new _(new V),cameraNear:new _(.3),cameraFar:new _(1e3),aspect:new _(1),time:new _(0)},blending:Ee,toneMapped:!1,depthWrite:!1,depthTest:!1,dithering:s}),e&&this.setShaderParts(e),t&&this.setDefines(t),n&&this.setUniforms(n),this.copyCameraSettings(r)}set inputBuffer(e){this.uniforms.inputBuffer.value=e}setInputBuffer(e){this.uniforms.inputBuffer.value=e}get depthBuffer(){return this.uniforms.depthBuffer.value}set depthBuffer(e){this.uniforms.depthBuffer.value=e}get depthPacking(){return Number(this.defines.DEPTH_PACKING)}set depthPacking(e){this.defines.DEPTH_PACKING=e.toFixed(0),this.needsUpdate=!0}setDepthBuffer(e,t=_e){this.depthBuffer=e,this.depthPacking=t}setShaderData(e){this.setShaderParts(e.shaderParts),this.setDefines(e.defines),this.setUniforms(e.uniforms),this.setExtensions(e.extensions)}setShaderParts(e){return this.fragmentShader=hi.replace(A.FRAGMENT_HEAD,e.get(A.FRAGMENT_HEAD)||"").replace(A.FRAGMENT_MAIN_UV,e.get(A.FRAGMENT_MAIN_UV)||"").replace(A.FRAGMENT_MAIN_IMAGE,e.get(A.FRAGMENT_MAIN_IMAGE)||""),this.vertexShader=pi.replace(A.VERTEX_HEAD,e.get(A.VERTEX_HEAD)||"").replace(A.VERTEX_MAIN_SUPPORT,e.get(A.VERTEX_MAIN_SUPPORT)||""),this.needsUpdate=!0,this}setDefines(e){for(const t of e.entries())this.defines[t[0]]=t[1];return this.needsUpdate=!0,this}setUniforms(e){for(const t of e.entries())this.uniforms[t[0]]=t[1];return this}setExtensions(e){this.extensions={};for(const t of e)this.extensions[t]=!0;return this}get encodeOutput(){return this.defines.ENCODE_OUTPUT!==void 0}set encodeOutput(e){this.encodeOutput!==e&&(e?this.defines.ENCODE_OUTPUT="1":delete this.defines.ENCODE_OUTPUT,this.needsUpdate=!0)}isOutputEncodingEnabled(e){return this.encodeOutput}setOutputEncodingEnabled(e){this.encodeOutput=e}get time(){return this.uniforms.time.value}set time(e){this.uniforms.time.value=e}setDeltaTime(e){this.uniforms.time.value+=e}adoptCameraSettings(e){this.copyCameraSettings(e)}copyCameraSettings(e){e&&(this.uniforms.cameraNear.value=e.near,this.uniforms.cameraFar.value=e.far,e instanceof Ar?this.defines.PERSPECTIVE_CAMERA="1":delete this.defines.PERSPECTIVE_CAMERA,this.needsUpdate=!0)}setSize(e,t){const n=this.uniforms;n.resolution.value.set(e,t),n.texelSize.value.set(1/e,1/t),n.aspect.value=e/t}static get Section(){return A}};function un(e,t,n){for(const r of t){const s="$1"+e+r.charAt(0).toUpperCase()+r.slice(1),i=new RegExp("([^\\.])(\\b"+r+"\\b)","g");for(const a of n.entries())a[1]!==null&&n.set(a[0],a[1].replace(i,s))}}function mi(e,t,n){let r=t.getFragmentShader(),s=t.getVertexShader();const i=r!==void 0&&/mainImage/.test(r),a=r!==void 0&&/mainUv/.test(r);if(n.attributes|=t.getAttributes(),r===void 0)throw new Error(`Missing fragment shader (${t.name})`);if(a&&(n.attributes&he.CONVOLUTION)!==0)throw new Error(`Effects that transform UVs are incompatible with convolution effects (${t.name})`);if(!i&&!a)throw new Error(`Could not find mainImage or mainUv function (${t.name})`);{const o=/\w+\s+(\w+)\([\w\s,]*\)\s*{/g,c=n.shaderParts;let u=c.get(A.FRAGMENT_HEAD)||"",d=c.get(A.FRAGMENT_MAIN_UV)||"",f=c.get(A.FRAGMENT_MAIN_IMAGE)||"",v=c.get(A.VERTEX_HEAD)||"",m=c.get(A.VERTEX_MAIN_SUPPORT)||"";const E=new Set,w=new Set;if(a&&(d+=`	${e}MainUv(UV);
`,n.uvTransformation=!0),s!==null&&/mainSupport/.test(s)){const b=/mainSupport *\([\w\s]*?uv\s*?\)/.test(s);m+=`	${e}MainSupport(`,m+=b?`vUv);
`:`);
`;for(const p of s.matchAll(/(?:varying\s+\w+\s+([\S\s]*?);)/g))for(const x of p[1].split(/\s*,\s*/))n.varyings.add(x),E.add(x),w.add(x);for(const p of s.matchAll(o))w.add(p[1])}for(const b of r.matchAll(o))w.add(b[1]);for(const b of t.defines.keys())w.add(b.replace(/\([\w\s,]*\)/g,""));for(const b of t.uniforms.keys())w.add(b);w.delete("while"),w.delete("for"),w.delete("if"),t.uniforms.forEach((b,p)=>n.uniforms.set(e+p.charAt(0).toUpperCase()+p.slice(1),b)),t.defines.forEach((b,p)=>n.defines.set(e+p.charAt(0).toUpperCase()+p.slice(1),b));const U=new Map([["fragment",r],["vertex",s]]);un(e,w,n.defines),un(e,w,U),r=U.get("fragment"),s=U.get("vertex");const R=t.blendMode;if(n.blendModes.set(R.blendFunction,R),i){t.inputColorSpace!==null&&t.inputColorSpace!==n.colorSpace&&(f+=t.inputColorSpace===H?`color0 = sRGBTransferOETF(color0);
	`:`color0 = sRGBToLinear(color0);
	`),t.outputColorSpace!==Qe?n.colorSpace=t.outputColorSpace:t.inputColorSpace!==null&&(n.colorSpace=t.inputColorSpace);const b=/MainImage *\([\w\s,]*?depth[\w\s,]*?\)/;f+=`${e}MainImage(color0, UV, `,(n.attributes&he.DEPTH)!==0&&b.test(r)&&(f+="depth, ",n.readDepth=!0),f+=`color1);
	`;const p=e+"BlendOpacity";n.uniforms.set(p,R.opacity),f+=`color0 = blend${R.blendFunction}(color0, color1, ${p});

	`,u+=`uniform float ${p};

`}if(u+=r+`
`,s!==null&&(v+=s+`
`),c.set(A.FRAGMENT_HEAD,u),c.set(A.FRAGMENT_MAIN_UV,d),c.set(A.FRAGMENT_MAIN_IMAGE,f),c.set(A.VERTEX_HEAD,v),c.set(A.VERTEX_MAIN_SUPPORT,m),t.extensions!==null)for(const b of t.extensions)n.extensions.add(b)}}var gi=class extends ne{constructor(e,...t){super("EffectPass"),this.fullscreenMaterial=new vi(null,null,null,e),this.listener=n=>this.handleEvent(n),this.effects=[],this.setEffects(t),this.skipRendering=!1,this.minTime=1,this.maxTime=Number.POSITIVE_INFINITY,this.timeScale=1}set mainScene(e){for(const t of this.effects)t.mainScene=e}set mainCamera(e){this.fullscreenMaterial.copyCameraSettings(e);for(const t of this.effects)t.mainCamera=e}get encodeOutput(){return this.fullscreenMaterial.encodeOutput}set encodeOutput(e){this.fullscreenMaterial.encodeOutput=e}get dithering(){return this.fullscreenMaterial.dithering}set dithering(e){const t=this.fullscreenMaterial;t.dithering=e,t.needsUpdate=!0}setEffects(e){for(const t of this.effects)t.removeEventListener("change",this.listener);this.effects=e.sort((t,n)=>n.attributes-t.attributes);for(const t of this.effects)t.addEventListener("change",this.listener)}updateMaterial(){const e=new cs;let t=0;for(const a of this.effects)if(a.blendMode.blendFunction===M.DST)e.attributes|=a.getAttributes()&he.DEPTH;else{if((e.attributes&a.getAttributes()&he.CONVOLUTION)!==0)throw new Error(`Convolution effects cannot be merged (${a.name})`);mi("e"+t++,a,e)}let n=e.shaderParts.get(A.FRAGMENT_HEAD),r=e.shaderParts.get(A.FRAGMENT_MAIN_IMAGE),s=e.shaderParts.get(A.FRAGMENT_MAIN_UV);const i=/\bblend\b/g;for(const a of e.blendModes.values())n+=a.getShaderCode().replace(i,`blend${a.blendFunction}`)+`
`;(e.attributes&he.DEPTH)!==0?(e.readDepth&&(r=`float depth = readDepth(UV);

	`+r),this.needsDepthTexture=this.getDepthTexture()===null):this.needsDepthTexture=!1,e.colorSpace===H&&(r+=`color0 = sRGBToLinear(color0);
	`),e.uvTransformation?(s=`vec2 transformedUv = vUv;
`+s,e.defines.set("UV","transformedUv")):e.defines.set("UV","vUv"),e.shaderParts.set(A.FRAGMENT_HEAD,n),e.shaderParts.set(A.FRAGMENT_MAIN_IMAGE,r),e.shaderParts.set(A.FRAGMENT_MAIN_UV,s);for(const[a,o]of e.shaderParts)o!==null&&e.shaderParts.set(a,o.trim().replace(/^#/,`
#`));this.skipRendering=t===0,this.needsSwap=!this.skipRendering,this.fullscreenMaterial.setShaderData(e)}recompile(){this.updateMaterial()}getDepthTexture(){return this.fullscreenMaterial.depthBuffer}setDepthTexture(e,t=_e){this.fullscreenMaterial.depthBuffer=e,this.fullscreenMaterial.depthPacking=t;for(const n of this.effects)n.setDepthTexture(e,t)}render(e,t,n,r,s){for(const i of this.effects)i.update(e,t,r);if(!this.skipRendering||this.renderToScreen){const i=this.fullscreenMaterial;i.inputBuffer=t.texture,i.time+=r*this.timeScale,e.setRenderTarget(this.renderToScreen?null:n),e.render(this.scene,this.camera)}}setSize(e,t){this.fullscreenMaterial.setSize(e,t);for(const n of this.effects)n.setSize(e,t)}initialize(e,t,n){this.renderer=e;for(const r of this.effects)r.initialize(e,t,n);this.updateMaterial(),n!==void 0&&n!==ge&&(this.fullscreenMaterial.defines.FRAMEBUFFER_PRECISION_HIGH="1")}dispose(){super.dispose();for(const e of this.effects)e.removeEventListener("change",this.listener),e.dispose()}handleEvent(e){switch(e.type){case"change":this.recompile();break}}},xi=class extends ne{constructor(e,t,{renderTarget:n,resolutionScale:r=1,width:s=Z.AUTO_SIZE,height:i=Z.AUTO_SIZE,resolutionX:a=s,resolutionY:o=i}={}){super("NormalPass"),this.needsSwap=!1,this.renderPass=new qn(e,t,new _r);const c=this.renderPass;c.ignoreBackground=!0,c.skipShadowMapUpdate=!0;const u=c.getClearPass();u.overrideClearColor=new me(7829503),u.overrideClearAlpha=1,this.renderTarget=n,this.renderTarget===void 0&&(this.renderTarget=new ae(1,1,{minFilter:qe,magFilter:qe}),this.renderTarget.texture.name="NormalPass.Target");const d=this.resolution=new Z(this,a,o,r);d.addEventListener("change",f=>this.setSize(d.baseWidth,d.baseHeight))}set mainScene(e){this.renderPass.mainScene=e}set mainCamera(e){this.renderPass.mainCamera=e}get texture(){return this.renderTarget.texture}getTexture(){return this.renderTarget.texture}getResolution(){return this.resolution}getResolutionScale(){return this.resolution.scale}setResolutionScale(e){this.resolution.scale=e}render(e,t,n,r,s){const i=this.renderToScreen?null:this.renderTarget;this.renderPass.render(e,i,i)}setSize(e,t){const n=this.resolution;n.setBaseSize(e,t),this.renderTarget.setSize(n.width,n.height)}};const Si=h.createContext(null),dn=e=>(e.getAttributes()&he.CONVOLUTION)===he.CONVOLUTION,fn=wt.memo(h.forwardRef(({children:e,camera:t,scene:n,resolutionScale:r,enabled:s=!0,renderPriority:i=1,autoClear:a=!0,depthBuffer:o,enableNormalPass:c,stencilBuffer:u,multisampling:d=8,frameBufferType:f=Cr},v)=>{const{gl:m,scene:E,camera:w,size:U}=ft(),R=n||E,b=t||w,[p,x,T]=h.useMemo(()=>{const I=jr(),L=new ls(m,{depthBuffer:o,stencilBuffer:u,multisampling:d>0&&I?d:0,frameBufferType:f});L.addPass(new qn(R,b));let j=null,z=null;return c&&(z=new xi(R,b),z.enabled=!1,L.addPass(z),r!==void 0&&I&&(j=new ui({normalBuffer:z.texture,resolutionScale:r}),j.enabled=!1,L.addPass(j))),[L,z,j]},[b,m,o,u,d,f,R,c,r]);h.useEffect(()=>p?.setSize(U.width,U.height),[p,U]),Se((I,L)=>{if(s){const j=m.autoClear;m.autoClear=a,u&&!a&&m.clearStencil(),p.render(L),m.autoClear=j}},s?i:0);const P=h.useRef(null);h.useLayoutEffect(()=>{var I;const L=[],j=(I=P.current)==null?void 0:I.__r3f;if(j&&p){const z=j.objects;for(let F=0;F<z.length;F++){const W=z[F];if(W instanceof Je){const S=[W];if(!dn(W)){let N=null;for(;(N=z[F+1])instanceof Je&&!dn(N);)S.push(N),F++}const y=new gi(b,...S);L.push(y)}else W instanceof ne&&L.push(W)}for(const F of L)p?.addPass(F);x&&(x.enabled=!0),T&&(T.enabled=!0)}return()=>{for(const z of L)p?.removePass(z);x&&(x.enabled=!1),T&&(T.enabled=!1)}},[p,e,b,x,T]),h.useEffect(()=>{const I=m.toneMapping;return m.toneMapping=Dr,()=>{m.toneMapping=I}},[m]);const D=h.useMemo(()=>({composer:p,normalPass:x,downSamplingPass:T,resolutionScale:r,camera:b,scene:R}),[p,x,T,r,b,R]);return h.useImperativeHandle(v,()=>p,[p]),l.jsx(Si.Provider,{value:D,children:l.jsx("group",{ref:P,children:e})})}));let yi=0;const hn=new WeakMap,Qn=(e,t)=>wt.forwardRef(function({blendFunction:r=t?.blendFunction,opacity:s=t?.opacity,...i},a){let o=hn.get(e);if(!o){const d=`@react-three/postprocessing/${e.name}-${yi++}`;Pr({[d]:e}),hn.set(e,o=d)}const c=ft(d=>d.camera),u=wt.useMemo(()=>{var d,f;return[...(d=t?.args)!=null?d:[],...(f=i.args)!=null?f:[{...t,...i}]]},[JSON.stringify(i)]);return l.jsx(o,{camera:c,"blendMode-blendFunction":r,"blendMode-opacity-value":s,...i,ref:a,args:u})}),pn=Qn(ai,{blendFunction:M.ADD}),bi=Qn(fi);function Ke(e,t){return e==null||t==null?NaN:e<t?-1:e>t?1:e>=t?0:NaN}function Ei(e,t){return e==null||t==null?NaN:t<e?-1:t>e?1:t>=e?0:NaN}function Jn(e){let t,n,r;e.length!==2?(t=Ke,n=(o,c)=>Ke(e(o),c),r=(o,c)=>e(o)-c):(t=e===Ke||e===Ei?e:wi,n=e,r=e);function s(o,c,u=0,d=o.length){if(u<d){if(t(c,c)!==0)return d;do{const f=u+d>>>1;n(o[f],c)<0?u=f+1:d=f}while(u<d)}return u}function i(o,c,u=0,d=o.length){if(u<d){if(t(c,c)!==0)return d;do{const f=u+d>>>1;n(o[f],c)<=0?u=f+1:d=f}while(u<d)}return u}function a(o,c,u=0,d=o.length){const f=s(o,c,u,d-1);return f>u&&r(o[f-1],c)>-r(o[f],c)?f-1:f}return{left:s,center:a,right:i}}function wi(){return 0}function Ti(e){return e===null?NaN:+e}Jn(Ke);Jn(Ti).center;class Ie{constructor(){this._partials=new Float64Array(32),this._n=0}add(t){const n=this._partials;let r=0;for(let s=0;s<this._n&&s<32;s++){const i=n[s],a=t+i,o=Math.abs(t)<Math.abs(i)?t-(a-i):i-(a-t);o&&(n[r++]=o),t=a}return n[r]=t,this._n=r+1,this}valueOf(){const t=this._partials;let n=this._n,r,s,i,a=0;if(n>0){for(a=t[--n];n>0&&(r=a,s=t[--n],a=r+s,i=s-(a-r),!i););n>0&&(i<0&&t[n-1]<0||i>0&&t[n-1]>0)&&(s=i*2,r=a+s,s==r-a&&(a=r))}return a}}var Pe=1e-6,et=1e-12,pe=Math.PI,tt=pe/2,vn=pe/4,er=pe*2,mn=180/pe,q=pe/180,Rt=Math.abs,ht=Math.atan2,k=Math.cos,Bt=Math.hypot,G=Math.sin,Mi=Math.sign||function(e){return e>0?1:e<0?-1:0},$t=Math.sqrt;function Xt(e){return e>1?tt:e<-1?-tt:Math.asin(e)}function ye(){}function nt(e,t){e&&xn.hasOwnProperty(e.type)&&xn[e.type](e,t)}var gn={Feature:function(e,t){nt(e.geometry,t)},FeatureCollection:function(e,t){for(var n=e.features,r=-1,s=n.length;++r<s;)nt(n[r].geometry,t)}},xn={Sphere:function(e,t){t.sphere()},Point:function(e,t){e=e.coordinates,t.point(e[0],e[1],e[2])},MultiPoint:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)e=n[r],t.point(e[0],e[1],e[2])},LineString:function(e,t){At(e.coordinates,t,0)},MultiLineString:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)At(n[r],t,0)},Polygon:function(e,t){Sn(e.coordinates,t)},MultiPolygon:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)Sn(n[r],t)},GeometryCollection:function(e,t){for(var n=e.geometries,r=-1,s=n.length;++r<s;)nt(n[r],t)}};function At(e,t,n){var r=-1,s=e.length-n,i;for(t.lineStart();++r<s;)i=e[r],t.point(i[0],i[1],i[2]);t.lineEnd()}function Sn(e,t){var n=-1,r=e.length;for(t.polygonStart();++n<r;)At(e[n],t,1);t.polygonEnd()}function tr(e,t){e&&gn.hasOwnProperty(e.type)?gn[e.type](e,t):nt(e,t)}function yn(e){var t=e[0],n=e[1],r=k(n);return[r*k(t),r*G(t),G(n)]}function bn(e,t){return[e[1]*t[2]-e[2]*t[1],e[2]*t[0]-e[0]*t[2],e[0]*t[1]-e[1]*t[0]]}function En(e){var t=$t(e[0]*e[0]+e[1]*e[1]+e[2]*e[2]);e[0]/=t,e[1]/=t,e[2]/=t}var Ne,rt,st,it,at,ot,lt,ct,Ut,Ct,Dt,nr,rr,Q,J,ee,ie={sphere:ye,point:Kt,lineStart:wn,lineEnd:Tn,polygonStart:function(){ie.lineStart=Bi,ie.lineEnd=Ai},polygonEnd:function(){ie.lineStart=wn,ie.lineEnd=Tn}};function Kt(e,t){e*=q,t*=q;var n=k(t);He(n*k(e),n*G(e),G(t))}function He(e,t,n){++Ne,st+=(e-st)/Ne,it+=(t-it)/Ne,at+=(n-at)/Ne}function wn(){ie.point=_i}function _i(e,t){e*=q,t*=q;var n=k(t);Q=n*k(e),J=n*G(e),ee=G(t),ie.point=Ri,He(Q,J,ee)}function Ri(e,t){e*=q,t*=q;var n=k(t),r=n*k(e),s=n*G(e),i=G(t),a=ht($t((a=J*i-ee*s)*a+(a=ee*r-Q*i)*a+(a=Q*s-J*r)*a),Q*r+J*s+ee*i);rt+=a,ot+=a*(Q+(Q=r)),lt+=a*(J+(J=s)),ct+=a*(ee+(ee=i)),He(Q,J,ee)}function Tn(){ie.point=Kt}function Bi(){ie.point=Ui}function Ai(){sr(nr,rr),ie.point=Kt}function Ui(e,t){nr=e,rr=t,e*=q,t*=q,ie.point=sr;var n=k(t);Q=n*k(e),J=n*G(e),ee=G(t),He(Q,J,ee)}function sr(e,t){e*=q,t*=q;var n=k(t),r=n*k(e),s=n*G(e),i=G(t),a=J*i-ee*s,o=ee*r-Q*i,c=Q*s-J*r,u=Bt(a,o,c),d=Xt(u),f=u&&-d/u;Ut.add(f*a),Ct.add(f*o),Dt.add(f*c),rt+=d,ot+=d*(Q+(Q=r)),lt+=d*(J+(J=s)),ct+=d*(ee+(ee=i)),He(Q,J,ee)}function Ci(e){Ne=rt=st=it=at=ot=lt=ct=0,Ut=new Ie,Ct=new Ie,Dt=new Ie,tr(e,ie);var t=+Ut,n=+Ct,r=+Dt,s=Bt(t,n,r);return s<et&&(t=ot,n=lt,r=ct,rt<Pe&&(t=st,n=it,r=at),s=Bt(t,n,r),s<et)?[NaN,NaN]:[ht(n,t)*mn,Xt(r/s)*mn]}function bt(e){return Rt(e[0])<=pe?e[0]:Mi(e[0])*((Rt(e[0])+pe)%er-pe)}function Di(e,t){var n=bt(t),r=t[1],s=G(r),i=[G(n),-k(n),0],a=0,o=0,c=new Ie;s===1?r=tt+Pe:s===-1&&(r=-tt-Pe);for(var u=0,d=e.length;u<d;++u)if(v=(f=e[u]).length)for(var f,v,m=f[v-1],E=bt(m),w=m[1]/2+vn,U=G(w),R=k(w),b=0;b<v;++b,E=x,U=P,R=D,m=p){var p=f[b],x=bt(p),T=p[1]/2+vn,P=G(T),D=k(T),I=x-E,L=I>=0?1:-1,j=L*I,z=j>pe,F=U*P;if(c.add(ht(F*L*G(j),R*D+F*k(j))),a+=z?I+L*er:I,z^E>=n^x>=n){var W=bn(yn(m),yn(p));En(W);var S=bn(i,W);En(S);var y=(z^I>=0?-1:1)*Xt(S[2]);(r>y||r===y&&(W[0]||W[1]))&&(o+=z^I>=0?1:-1)}}return(a<-Pe||a<Pe&&c<-et)^o&1}var Pt,Nt,Ye,Ze,Me={sphere:ye,point:ye,lineStart:Pi,lineEnd:ye,polygonStart:ye,polygonEnd:ye};function Pi(){Me.point=Ii,Me.lineEnd=Ni}function Ni(){Me.point=Me.lineEnd=ye}function Ii(e,t){e*=q,t*=q,Nt=e,Ye=G(t),Ze=k(t),Me.point=zi}function zi(e,t){e*=q,t*=q;var n=G(t),r=k(t),s=Rt(e-Nt),i=k(s),a=G(s),o=r*a,c=Ze*n-Ye*r*i,u=Ye*n+Ze*r*i;Pt.add(ht($t(o*o+c*c),u)),Nt=e,Ye=n,Ze=r}function Oi(e){return Pt=new Ie,tr(e,Me),+Pt}var It=[null,null],Li={type:"LineString",coordinates:It};function zt(e,t){return It[0]=e,It[1]=t,Oi(Li)}var Mn={Feature:function(e,t){return ut(e.geometry,t)},FeatureCollection:function(e,t){for(var n=e.features,r=-1,s=n.length;++r<s;)if(ut(n[r].geometry,t))return!0;return!1}},_n={Sphere:function(){return!0},Point:function(e,t){return Rn(e.coordinates,t)},MultiPoint:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)if(Rn(n[r],t))return!0;return!1},LineString:function(e,t){return Bn(e.coordinates,t)},MultiLineString:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)if(Bn(n[r],t))return!0;return!1},Polygon:function(e,t){return An(e.coordinates,t)},MultiPolygon:function(e,t){for(var n=e.coordinates,r=-1,s=n.length;++r<s;)if(An(n[r],t))return!0;return!1},GeometryCollection:function(e,t){for(var n=e.geometries,r=-1,s=n.length;++r<s;)if(ut(n[r],t))return!0;return!1}};function ut(e,t){return e&&_n.hasOwnProperty(e.type)?_n[e.type](e,t):!1}function Rn(e,t){return zt(e,t)===0}function Bn(e,t){for(var n,r,s,i=0,a=e.length;i<a;i++){if(r=zt(e[i],t),r===0||i>0&&(s=zt(e[i],e[i-1]),s>0&&n<=s&&r<=s&&(n+r-s)*(1-Math.pow((n-r)/s,2))<et*s))return!0;n=r}return!1}function An(e,t){return!!Di(e.map(Fi),ir(t))}function Fi(e){return e=e.map(ir),e.pop(),e}function ir(e){return[e[0]*q,e[1]*q]}function Hi(e,t){return(e&&Mn.hasOwnProperty(e.type)?Mn[e.type]:ut)(e,t)}const pt=1,Un=Math.PI/180,Cn=180/Math.PI;function Yt(e){let t=e;for(;t<-180;)t+=360;for(;t>180;)t-=360;return t}function Le(e,t,n=pt){const r=(t+180)*Un,s=(90-e)*Un,i=Math.sin(s);return new te(-n*Math.cos(r)*i,n*Math.cos(s),n*Math.sin(r)*i)}function Gi(e){const t=e.clone().normalize(),n=Math.asin(O.clamp(t.y,-1,1))*Cn,r=Yt(Math.atan2(t.z,-t.x)*Cn-180);return{lat:n,lon:r}}function ki(e,t,n){const r=[Yt(n),t];for(const s of e)if(Hi(s,r))return s;return null}function ar(e){if(!e)return"";const t=e.properties;return typeof t.ADMIN=="string"&&t.ADMIN||typeof t.NAME=="string"&&t.NAME||"Unknown territory"}function ji(e){if(!e)return"—";const t=e.properties,n=[t.ISO_A2_EH,t.ISO_A2,t.WB_A2];for(const r of n)if(typeof r=="string"&&/^[A-Z]{2}$/.test(r))return r;return"—"}function Wi(e){if(!e)return null;const t=Ci(e);return!Number.isFinite(t[0])||!Number.isFinite(t[1])?null:[Yt(t[0]),t[1]]}function Vi(e){return typeof e!="number"||!Number.isFinite(e)?"—":new Intl.NumberFormat("en-US",{notation:"compact",maximumFractionDigits:1}).format(e)}function $i(e){return typeof e!="number"||!Number.isFinite(e)?"—":e>=1e6?`$${(e/1e6).toFixed(1)}T`:e>=1e3?`$${(e/1e3).toFixed(1)}B`:`$${e.toFixed(0)}M`}function Dn(e,t){const n=t==="lat"?e>=0?"N":"S":e>=0?"E":"W";return`${Math.abs(e).toFixed(2)}° ${n}`}function or(e,t){const{geometry:n}=e;if(!(!n||!n.coordinates)){if(n.type==="Polygon"){const r=n.coordinates;Array.isArray(r)&&t(r);return}if(n.type==="MultiPolygon"){const r=n.coordinates;if(!Array.isArray(r))return;for(const s of r)Array.isArray(s)&&t(s)}}}function Xi(e,t,n){if(!Array.isArray(e)||e.length<2)return;let r=null;for(const s of e){if(!Array.isArray(s)||s.length<2)continue;const[i,a]=s;if(!Number.isFinite(i)||!Number.isFinite(a))continue;const o={lon:i,lat:a,point:Le(a,i,n)};r&&Math.abs(o.lon-r.lon)<=180&&(t.push(r.point.x,r.point.y,r.point.z),t.push(o.point.x,o.point.y,o.point.z)),r=o}}function Ki(e,t=pt*1.005){const n=[];for(const r of e)or(r,s=>{for(const i of s)Xi(i,n,t)});return new Float32Array(n)}function Yi(e,t=pt*1.012){if(!e)return[];const n=[];return or(e,r=>{for(const s of r){if(!Array.isArray(s)||s.length<2)continue;let i=[],a=null;for(const o of s){if(!Array.isArray(o)||o.length<2)continue;const[c,u]=o;if(!Number.isFinite(c)||!Number.isFinite(u))continue;a!==null&&Math.abs(c-a)>180&&(i.length>1&&n.push(i),i=[]);const d=Le(u,c,t);i.push([d.x,d.y,d.z]),a=c}i.length>1&&n.push(i)}}),n}function Zi(e,t,n,r,s=48,i=.12){const a=Le(e,t).normalize(),o=Le(n,r).normalize(),c=a.angleTo(o),u=new te().crossVectors(a,o);if(u.lengthSq()<1e-8)return[a.clone(),o.clone()];u.normalize();const d=[];for(let f=0;f<=s;f+=1){const v=f/s,m=a.clone().applyAxisAngle(u,c*v),E=pt+Math.sin(Math.PI*v)*(i+c*.32);d.push(m.multiplyScalar(E))}return d}function lr(e,t){const[n,r]=h.useState(null);return h.useEffect(()=>{const s=e();return r(s),()=>{s.dispose(),r(null)}},t),n}const qi=`
  varying vec3 vViewNormal;
  varying vec3 vWorldNormal;

  void main() {
    vViewNormal = normalize(normalMatrix * normal);
    vWorldNormal = normalize(mat3(modelMatrix) * normal);
    gl_Position = projectionMatrix * modelViewMatrix * vec4(position, 1.0);
  }
`,Qi=`
  uniform vec3 uColor;
  uniform vec3 uSunDirection;
  varying vec3 vViewNormal;
  varying vec3 vWorldNormal;

  void main() {
    float rim = pow(max(0.68 - dot(normalize(vViewNormal), vec3(0.0, 0.0, 1.0)), 0.0), 2.8);
    float sun = smoothstep(-0.35, 0.55, dot(normalize(vWorldNormal), normalize(uSunDirection)));
    vec3 color = uColor * rim * (0.42 + 1.05 * sun);
    gl_FragColor = vec4(color, rim * 0.92);
  }
`;function Ji({sunDirection:e,segments:t=64}){const n=h.useMemo(()=>({uColor:{value:new te(.16,.52,1)},uSunDirection:{value:e.clone()}}),[e]);return l.jsxs("mesh",{scale:1.08,renderOrder:2,children:[l.jsx("sphereGeometry",{args:[1,t,t]}),l.jsx("shaderMaterial",{uniforms:n,vertexShader:qi,fragmentShader:Qi,side:Ce,transparent:!0,depthWrite:!1,blending:Fe,toneMapped:!1})]})}const Ot=new te(4.6,2.4,5.2).normalize(),Pn=Math.PI*2,dt=[{name:"New York",lat:40.71,lon:-74.01},{name:"São Paulo",lat:-23.55,lon:-46.63},{name:"London",lat:51.51,lon:-.13},{name:"Frankfurt",lat:50.11,lon:8.68},{name:"Dubai",lat:25.2,lon:55.27},{name:"Singapore",lat:1.35,lon:103.82},{name:"Tokyo",lat:35.68,lon:139.69},{name:"Sydney",lat:-33.87,lon:151.21},{name:"Cape Town",lat:-33.92,lon:18.42},{name:"Los Angeles",lat:34.05,lon:-118.24}],ea=[[2,0],[2,3],[0,9],[1,0],[1,8],[3,4],[4,5],[5,6],[6,7],[5,7],[9,6],[0,7]];function ta(e){const[t,n]=h.useState(null);return h.useEffect(()=>{const r=new zr({map:e.day,bumpMap:e.elevation,bumpScale:.02,roughnessMap:e.roughness,roughness:1,metalness:.02,emissiveMap:e.night,emissive:new me("#ffd39a"),emissiveIntensity:1.4});return r.onBeforeCompile=s=>{s.uniforms.uSunDirection={value:Ot.clone()},s.vertexShader=s.vertexShader.replace("#include <common>",`#include <common>
           varying vec3 vLeoWorldNormal;`).replace("#include <worldpos_vertex>",`#include <worldpos_vertex>
           vLeoWorldNormal = normalize(mat3(modelMatrix) * objectNormal);`),s.fragmentShader=s.fragmentShader.replace("#include <common>",`#include <common>
           uniform vec3 uSunDirection;
           varying vec3 vLeoWorldNormal;`).replace("#include <emissivemap_fragment>",`#include <emissivemap_fragment>
           float leoNight = smoothstep(0.18, -0.34, dot(normalize(vLeoWorldNormal), normalize(uSunDirection)));
           totalEmissiveRadiance *= leoNight;`),r.userData.shader=s},r.customProgramCacheKey=()=>"leo-access-earth-night-mask-v1",n(r),()=>{r.dispose(),n(null)}},[e]),t}function na({textures:e,segments:t,earthMeshRef:n}){const r=ta(e);return l.jsxs("mesh",{ref:n,renderOrder:0,children:[l.jsx("sphereGeometry",{args:[1,t,t]}),r?l.jsx("primitive",{object:r,attach:"material"}):null]})}function ra({textures:e,segments:t,reducedMotion:n}){const r=h.useRef(null);return Se((s,i)=>{!n&&r.current&&(r.current.rotation.y+=i*.0045)}),l.jsxs("mesh",{ref:r,scale:1.012,renderOrder:1,children:[l.jsx("sphereGeometry",{args:[1,t,t]}),l.jsx("meshStandardMaterial",{map:e.clouds,color:"#dff5ff",transparent:!0,opacity:.62,alphaTest:.01,depthWrite:!1,roughness:1,metalness:0})]})}function sa({countries:e}){const t=lr(()=>{const n=e?Ki(e.features):new Float32Array,r=new kt;return r.setAttribute("position",new Oe(n,3)),r},[e]);return t?l.jsx("lineSegments",{geometry:t,renderOrder:3,frustumCulled:!1,children:l.jsx("lineBasicMaterial",{color:"#4fd4ff",transparent:!0,opacity:.3,blending:Fe,depthWrite:!1,toneMapped:!1})}):null}function cr({lat:e,lon:t,delay:n,color:r,scale:s=1,animated:i=!0}){const a=h.useRef(null),o=h.useMemo(()=>Le(e,t,1.014),[e,t]);return Se(({clock:c})=>{if(!a.current||!i)return;const u=(c.elapsedTime*.42+n)%1;a.current.scale.setScalar(.8+u*2.1);const d=a.current.material;d.opacity=(1-u)*.45}),l.jsxs("group",{position:o,children:[l.jsxs("mesh",{children:[l.jsx("sphereGeometry",{args:[.0075*s,8,8]}),l.jsx("meshBasicMaterial",{color:r,toneMapped:!1})]}),l.jsx(Xr,{children:l.jsxs("mesh",{ref:a,renderOrder:4,children:[l.jsx("ringGeometry",{args:[.014*s,.0185*s,32]}),l.jsx("meshBasicMaterial",{color:r,transparent:!0,opacity:.45,blending:Fe,depthWrite:!1,side:De,toneMapped:!1})]})})]})}function ia({count:e,animated:t}){return l.jsx("group",{children:dt.slice(0,e).map((n,r)=>l.jsx(cr,{lat:n.lat,lon:n.lon,delay:r*.17,color:r%3===0?"#2ff0a8":"#5ce7ff",scale:.85,animated:t},n.name))})}function aa({curve:e,offset:t,speed:n}){const r=h.useRef(null);return Se(({clock:s})=>{if(!r.current)return;const i=(s.elapsedTime*n+t)%1;r.current.position.copy(e.getPoint(i))}),l.jsxs("mesh",{ref:r,renderOrder:5,children:[l.jsx("sphereGeometry",{args:[.0065,6,6]}),l.jsx("meshBasicMaterial",{color:"#a7fff4",toneMapped:!1})]})}function oa({arcCount:e,reducedMotion:t}){const n=h.useMemo(()=>ea.slice(0,e),[e]),r=h.useMemo(()=>n.map(([i,a])=>{const o=dt[i],c=dt[a],u=Zi(o.lat,o.lon,c.lat,c.lon,56,.1);return new Ir(u,!1,"centripetal")}),[n]),s=lr(()=>{const i=[],a=[],o=new me("#1a4e9e"),c=new me("#71fff0"),u=new me;for(const f of r){const v=f.getPoints(44);for(let m=1;m<v.length;m+=1){const E=v[m-1],w=v[m],U=m/(v.length-1),R=Math.sin(Math.PI*U)**.6;i.push(E.x,E.y,E.z,w.x,w.y,w.z),u.copy(o).lerp(c,R),a.push(u.r,u.g,u.b,u.r,u.g,u.b)}}const d=new kt;return d.setAttribute("position",new Oe(new Float32Array(i),3)),d.setAttribute("color",new Oe(new Float32Array(a),3)),d},[r]);return l.jsxs("group",{children:[s?l.jsx("lineSegments",{geometry:s,renderOrder:2,frustumCulled:!1,children:l.jsx("lineBasicMaterial",{vertexColors:!0,transparent:!0,opacity:.46,blending:Fe,depthWrite:!1,toneMapped:!1})}):null,t?null:r.map((i,a)=>l.jsx(aa,{curve:i,offset:a*.173%1,speed:.032+a%4*.006},a))]})}function la({feature:e,point:t,animated:n}){const r=h.useMemo(()=>Yi(e,1.018),[e]);return l.jsxs("group",{children:[r.map((s,i)=>l.jsx(Kr,{points:s,color:"#7bffe7",lineWidth:1.35,transparent:!0,opacity:.92,depthWrite:!1,toneMapped:!1},i)),t?l.jsx(cr,{lat:t.lat,lon:t.lon,delay:0,color:"#8bffe9",scale:2.1,animated:n}):null]})}function ca({enabled:e,onDegrade:t}){const n=h.useRef({time:0,frames:0,done:!1});return Se((r,s)=>{if(!e||n.current.done)return;const i=n.current;i.time+=s,i.frames+=1,i.time>=4.5&&(i.frames/i.time<42?(i.done=!0,t()):(i.time=0,i.frames=0))}),null}function ua({level:e,light:t}){return e==="none"?null:e==="bloom"||t?l.jsx(fn,{multisampling:0,enableNormalPass:!1,children:l.jsx(pn,{intensity:t?.28:.34,luminanceThreshold:.3,luminanceSmoothing:.5,mipmapBlur:!0})}):l.jsxs(fn,{multisampling:0,enableNormalPass:!1,children:[l.jsx(pn,{intensity:.55,luminanceThreshold:.3,luminanceSmoothing:.5,mipmapBlur:!0}),l.jsx(bi,{eskil:!1,offset:.22,darkness:.58})]})}function Et(e,t){return e+Math.round((t-e)/Pn)*Pn}function da({textures:e,countries:t,quality:n,reducedMotion:r,theme:s,interactive:i,overlay:a,autoRotate:o,selectedFeature:c,selectionPoint:u,onSelect:d,onDegrade:f,apiRef:v}){const{camera:m,gl:E,size:w}=ft(),U=s==="light",R=U?"#e8f2fb":"#02050c",b=h.useRef(null),p=h.useRef(null),x=h.useMemo(()=>{const S=a?3.08:3.55;return{x:O.degToRad(18),y:-Math.PI/2-O.degToRad(8),zoom:S}},[a]),T=h.useRef({x:x.x,y:x.y}),P=h.useRef(x.zoom),D=a?{min:1.95,max:5.3}:{min:2.3,max:5.4},I=h.useRef({dragging:!1,moved:0,lastX:0,lastY:0,lastInteraction:0}),L=h.useRef(new Map),j=h.useRef({distance:0,zoom:x.zoom,active:!1}),z=h.useMemo(()=>new Nr,[]),F=h.useMemo(()=>new V,[]),W=h.useMemo(()=>{if(a||w.width<1040)return 0;const y=2*Math.tan(O.degToRad(m.fov*.5))*x.zoom*(w.width/Math.max(w.height,1));return Math.min(y*.15,.92)},[m,x.zoom,a,w.height,w.width]);return h.useEffect(()=>{const S=m;S.position.set(0,0,x.zoom),S.lookAt(0,0,0),S.updateProjectionMatrix()},[m,x.zoom]),h.useEffect(()=>{E.setClearColor(R,1)},[R,E]),h.useEffect(()=>(v.current={reset:()=>{T.current.x=x.x,T.current.y=Et(x.y,T.current.y),P.current=x.zoom,I.current.lastInteraction=performance.now()},focusOn:(S,y,N)=>{T.current.x=O.clamp(O.degToRad(S),-1.18,1.18),T.current.y=Et(-Math.PI/2-O.degToRad(y),T.current.y),P.current=O.clamp(N??Math.min(P.current,a?2.7:3.08),D.min,D.max),I.current.lastInteraction=performance.now()},zoomBy:S=>{P.current=O.clamp(P.current+S,D.min,D.max),I.current.lastInteraction=performance.now()}},()=>{v.current=null}),[v,x.x,x.y,x.zoom,a,D.max,D.min]),h.useEffect(()=>{const S=E.domElement;if(S.tabIndex=0,S.setAttribute("aria-label","Interactive 3D Earth. Drag to rotate, use plus and minus to zoom, arrow keys to orbit, and Home to reset. Select a country to show geographic information."),S.style.touchAction=a?"none":"pan-y",S.style.cursor=i?"grab":"default",!i)return;const y=I.current,N=j.current,Y=L.current,we=()=>{const g=Array.from(Y.values());return g.length<2?0:Math.hypot(g[0].x-g[1].x,g[0].y-g[1].y)},re=g=>{if(!b.current)return;const C=S.getBoundingClientRect();F.x=(g.clientX-C.left)/C.width*2-1,F.y=-((g.clientY-C.top)/C.height)*2+1,z.setFromCamera(F,m);const je=z.intersectObject(b.current,!1)[0];if(!je)return;const ur=b.current.worldToLocal(je.point.clone()),{lat:dr,lon:fr}=Gi(ur);d(dr,fr)},Ge=g=>{S.focus({preventScroll:!0}),Y.set(g.pointerId,{x:g.clientX,y:g.clientY}),y.lastInteraction=performance.now(),Y.size===2?(N.active=!0,N.distance=we(),N.zoom=P.current,y.dragging=!1,y.moved=100):(y.dragging=!0,y.moved=0,y.lastX=g.clientX,y.lastY=g.clientY),S.setPointerCapture?.(g.pointerId),S.style.cursor="grabbing"},Re=g=>{if(!Y.has(g.pointerId))return;if(Y.set(g.pointerId,{x:g.clientX,y:g.clientY}),N.active&&Y.size>=2){const je=we();N.distance>0&&(P.current=O.clamp(N.zoom*(N.distance/je),D.min,D.max)),y.moved=100,y.lastInteraction=performance.now();return}if(!y.dragging)return;const C=g.clientX-y.lastX,se=g.clientY-y.lastY;y.lastX=g.clientX,y.lastY=g.clientY,y.moved+=Math.abs(C)+Math.abs(se),T.current.y+=C*.0052,T.current.x=O.clamp(T.current.x+se*.0045,-1.18,1.18),y.lastInteraction=performance.now()},Be=(g,C=!1)=>{const se=Y.size===1&&!N.active&&y.moved<8&&!C;Y.delete(g.pointerId),Y.size<2&&(N.active=!1),Y.size===0&&(y.dragging=!1,y.lastInteraction=performance.now(),S.style.cursor="grab"),se&&re(g),S.hasPointerCapture?.(g.pointerId)&&S.releasePointerCapture(g.pointerId)},de=g=>Be(g),fe=g=>Be(g,!0),ke=g=>{if(!a)return;g.preventDefault();const C=Math.sign(g.deltaY);P.current=O.clamp(P.current+C*.24,D.min,D.max),y.lastInteraction=performance.now()},B=g=>{const C=g.key;let se=!0;C==="ArrowLeft"?T.current.y+=.12:C==="ArrowRight"?T.current.y-=.12:C==="ArrowUp"?T.current.x=O.clamp(T.current.x-.08,-1.18,1.18):C==="ArrowDown"?T.current.x=O.clamp(T.current.x+.08,-1.18,1.18):C==="+"||C==="="?P.current=O.clamp(P.current-.2,D.min,D.max):C==="-"||C==="_"?P.current=O.clamp(P.current+.2,D.min,D.max):C==="Home"?(T.current.x=x.x,T.current.y=Et(x.y,T.current.y),P.current=x.zoom):se=!1,se&&(g.preventDefault(),y.lastInteraction=performance.now())};return S.addEventListener("pointerdown",Ge),S.addEventListener("pointermove",Re),S.addEventListener("pointerup",de),S.addEventListener("pointercancel",fe),S.addEventListener("pointerleave",fe),S.addEventListener("wheel",ke,{passive:!1}),S.addEventListener("keydown",B),()=>{S.removeEventListener("pointerdown",Ge),S.removeEventListener("pointermove",Re),S.removeEventListener("pointerup",de),S.removeEventListener("pointercancel",fe),S.removeEventListener("pointerleave",fe),S.removeEventListener("wheel",ke),S.removeEventListener("keydown",B)}},[m,E,x.x,x.y,x.zoom,i,d,a,F,z,D.max,D.min]),Se((S,y)=>{const N=p.current;if(!N)return;const Y=I.current,we=performance.now();o&&!Y.dragging&&!j.current.active&&!r&&we-Y.lastInteraction>4800&&(T.current.y+=y*.028),N.rotation.y=O.damp(N.rotation.y,T.current.y,6.5,y),N.rotation.x=O.damp(N.rotation.x,T.current.x,7,y);const re=m;re.position.x=O.damp(re.position.x,0,6,y),re.position.y=O.damp(re.position.y,0,6,y),re.position.z=O.damp(re.position.z,P.current,5.2,y),re.lookAt(0,0,0)}),l.jsxs(l.Fragment,{children:[l.jsx("color",{attach:"background",args:[R]}),l.jsx("ambientLight",{intensity:.075}),l.jsx("directionalLight",{position:Ot.clone().multiplyScalar(12),intensity:2.65,color:"#fff3df"}),l.jsx("directionalLight",{position:[-5,-2,6],intensity:.3,color:"#2b6dff"}),l.jsx("hemisphereLight",{args:["#5ecbff","#01030a",.15]}),U?null:l.jsx(Jr,{radius:90,depth:60,count:n.stars,factor:3.4,saturation:0,fade:!0,speed:r?0:.24}),l.jsxs("group",{position:[W,0,0],children:[l.jsxs("group",{ref:p,rotation:[x.x,x.y,0],children:[l.jsx(na,{textures:e,segments:n.earthSegments,earthMeshRef:b}),l.jsx(ra,{textures:e,segments:n.cloudSegments,reducedMotion:r}),l.jsx(sa,{countries:t}),l.jsx(la,{feature:c,point:u,animated:!r}),l.jsx(ia,{count:n.tier==="low"?6:dt.length,animated:!r}),l.jsx(oa,{arcCount:n.arcs,reducedMotion:r})]}),l.jsx(Ji,{segments:n.cloudSegments,sunDirection:Ot})]}),l.jsx(ca,{enabled:n.effects!=="none"&&n.tier!=="low",onDegrade:f}),l.jsx(ua,{level:n.effects,light:U})]})}function fa(e){return l.jsx(da,{...e})}const Nn={textures:null,progress:0,error:!1},Xe=[{key:"day",file:"day.webp",colorSpace:H},{key:"night",file:"night.webp",colorSpace:H},{key:"clouds",file:"clouds.webp",colorSpace:H},{key:"elevation",file:"elevation.webp",colorSpace:Qe},{key:"roughness",file:"roughness.webp",colorSpace:Qe}];function ha(e){const[t,n]=h.useState(Nn);return h.useEffect(()=>{let r=!1;const s=new Or,i=e?"hd":"sd",a=[],o={};let c=0,u=!1;n(Nn);const d=()=>{r||u||(u=!0,n({textures:null,progress:c/Xe.length,error:!0}))};for(const f of Xe)s.load(`/earth/${i}/${f.file}`,v=>{if(r||u){v.dispose();return}v.colorSpace=f.colorSpace,v.wrapS=Lr,v.wrapT=Fr,v.minFilter=Hr,v.magFilter=ze,v.anisotropy=8,v.needsUpdate=!0,o[f.key]=v,a.push(v),c+=1,c===Xe.length?n({textures:o,progress:1,error:!1}):n(m=>({...m,progress:c/Xe.length,error:!1}))},void 0,d);return()=>{r=!0;for(const f of a)f.dispose();a.length=0}},[e]),t}const pa=[{label:"Europe · France",admin:"France"},{label:"North America · United States",admin:"United States of America"},{label:"South America · Brazil",admin:"Brazil"},{label:"Africa · Nigeria",admin:"Nigeria"},{label:"Middle East · Saudi Arabia",admin:"Saudi Arabia"},{label:"Asia · Japan",admin:"Japan"},{label:"Oceania · Australia",admin:"Australia"},{label:"South Asia · India",admin:"India"}];class va extends h.Component{constructor(){super(...arguments);Zt(this,"state",{failed:!1})}static getDerivedStateFromError(){return{failed:!0}}componentDidCatch(n,r){console.error("LEO ACCESS 3D scene failed",n,r.componentStack),this.props.onError?.()}render(){return this.state.failed?this.props.fallback:this.props.children}}function Lt({mode:e}){return l.jsxs("div",{className:`earth-static ${e}`,children:[l.jsx("div",{className:"earth-static-aura","aria-hidden":"true"}),l.jsx("img",{className:"earth-poster",src:e==="overlay"?"/earth/earth-poster.webp":"/earth/earth-poster-sm.webp",alt:"",width:e==="overlay"?1400:720,height:e==="overlay"?1400:720,loading:e==="inline"?"lazy":"eager",decoding:"async"})]})}function In({progress:e,mode:t}){return l.jsxs("div",{className:"earth-loading","aria-live":"polite",children:[l.jsx("img",{className:"earth-poster earth-loading-poster",src:t==="overlay"?"/earth/earth-poster.webp":"/earth/earth-poster-sm.webp",alt:"",width:t==="overlay"?1400:720,height:t==="overlay"?1400:720,decoding:"async"}),l.jsx("div",{className:"earth-loading-ring","aria-hidden":"true"}),l.jsx("div",{className:"earth-loading-copy",children:l.jsx("div",{className:"earth-loading-bar",children:l.jsx("span",{style:{width:`${Math.max(8,Math.round(e*100))}%`}})})})]})}function ma({selected:e,onReset:t}){const{feature:n,point:r}=e,s=n.properties,i=ar(n),a=ji(n),o=typeof s.CONTINENT=="string"?s.CONTINENT:typeof s.SUBREGION=="string"?s.SUBREGION:"—",c=typeof s.SUBREGION=="string"?s.SUBREGION:"—";return l.jsxs(On.aside,{className:"earth-country-panel glass",initial:{opacity:0,y:18,scale:.98},animate:{opacity:1,y:0,scale:1},exit:{opacity:0,y:12,scale:.985},transition:{duration:.28,ease:[.22,1,.36,1]},"aria-live":"polite",children:[l.jsxs("div",{className:"country-panel-top",children:[l.jsx("span",{className:"country-iso",children:a}),l.jsx("button",{type:"button",className:"icon-button",onClick:t,"aria-label":"Close country details",children:l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M6 6l12 12M18 6L6 18"})})})]}),l.jsx("span",{className:"section-kicker",children:"SELECTED TERRITORY"}),l.jsx("h3",{children:i}),l.jsx("p",{className:"country-region",children:o===c?o:`${o} · ${c}`}),l.jsxs("div",{className:"country-coordinates",children:[Dn(r.lat,"lat")," ",l.jsx("span",{children:"/"})," ",Dn(r.lon,"lon")]}),l.jsxs("dl",{className:"country-facts",children:[l.jsxs("div",{children:[l.jsx("dt",{children:"Population"}),l.jsx("dd",{children:Vi(s.POP_EST)})]}),l.jsxs("div",{children:[l.jsx("dt",{children:"GDP"}),l.jsx("dd",{children:$i(s.GDP_MD)})]})]}),l.jsx("button",{type:"button",className:"btn btn-ghost btn-sm country-reset",onClick:t,children:"Return to global view"})]})}function ga({mode:e,quality:t,reducedMotion:n,theme:r,onExplore:s,onReady:i,onRetry:a}){const o=ha(t.hdTextures),[c,u]=h.useState(null),[,d]=h.useState(!1),[f,v]=h.useState(null),[m,E]=h.useState(null),[w,U]=h.useState(!1),[R,b]=h.useState(!1),[p,x]=h.useState(!1),[T,P]=h.useState(!n),D=h.useRef(null),[I,L]=mr({rootMargin:"180px"}),j=gr(),z=zn("(max-width: 900px)"),F=e==="overlay"||!z,W=h.useRef(null),S=h.useRef(!1);h.useEffect(()=>{const B=new AbortController;return fetch("/data/ne_110m_admin_0_countries.json",{signal:B.signal}).then(g=>{if(!g.ok)throw new Error("Country geometry failed to load");return g.json()}).then(g=>{if(g?.type==="FeatureCollection"&&Array.isArray(g.features))u(g);else throw new Error("Unexpected country geometry payload")}).catch(g=>{g instanceof DOMException&&g.name==="AbortError"||(d(!0),console.warn("LEO ACCESS country geometry failed",g))}),()=>B.abort()},[]),h.useEffect(()=>{n&&P(!1)},[n]),h.useEffect(()=>{w&&!S.current&&(S.current=!0,i?.())},[w,i]);const y=h.useCallback(B=>{E(B),W.current&&window.clearTimeout(W.current),W.current=window.setTimeout(()=>E(null),3200)},[]);h.useEffect(()=>()=>{W.current&&window.clearTimeout(W.current)},[]);const N=h.useCallback(()=>{v(null),E(null),D.current?.reset()},[]),Y=h.useCallback(B=>{const g=Wi(B);if(!g){y("This territory has no usable centre point in the dataset.");return}const[C,se]=g;v({feature:B,point:{lat:se,lon:C}}),P(!1),D.current?.focusOn(se,C,e==="overlay"?2.55:2.9)},[e,y]),we=h.useCallback((B,g)=>{if(!c){y("Country boundaries are still loading.");return}const C=ki(c.features,B,g);if(!C){v(null),y("Open water selected — choose a landmass to inspect a country.");return}v({feature:C,point:{lat:B,lon:g}}),P(!1),D.current?.focusOn(B,g,e==="overlay"?2.55:2.9)},[c,e,y]),re=h.useCallback(B=>{if(!B||!c)return;const g=c.features.find(C=>C.properties.ADMIN===B||C.properties.NAME===B);g?Y(g):y("That territory is not available in the 1:110m dataset.")},[Y,c,y]),Ge=h.useCallback(()=>{x(!0)},[]),Re=h.useMemo(()=>p?{...t,effects:"none",dpr:[1,1]}:t,[p,t]),Be=o.error,de=Be||R,fe=!!o.textures,ke=R?"The WebGL scene stopped unexpectedly.":Be?"Could not load the 3D assets.":"The interactive globe could not start on this device.";return l.jsxs("div",{ref:I,className:`earth-experience ${e} ${F?"is-interactive":"is-passive"} ${p?"is-degraded":""}`,"data-in-view":L?"true":"false","data-canvas-ready":w?"true":"false",children:[l.jsxs("div",{className:"earth-visual","aria-hidden":!F,children:[fe&&!de?l.jsx(va,{fallback:l.jsx(Lt,{mode:e}),onError:()=>b(!0),children:l.jsx(Gr,{dpr:p?1:Re.dpr,frameloop:(L||e==="overlay")&&j?"always":"never",camera:{position:[0,0,e==="overlay"?3.08:3.55],fov:40,near:.1,far:240},gl:{alpha:!1,antialias:!0,powerPreference:"high-performance",preserveDrawingBuffer:!1},onCreated:({gl:B})=>{B.toneMapping=kr,B.toneMappingExposure=1.08,B.outputColorSpace=H,B.setClearColor(r==="light"?"#e8f2fb":"#02050c",1),B.domElement.addEventListener("webglcontextlost",g=>{g.preventDefault(),b(!0)},{once:!0}),U(!0)},children:l.jsx(fa,{textures:o.textures,countries:c,quality:Re,reducedMotion:n,theme:r,interactive:F,overlay:e==="overlay",autoRotate:T,selectedFeature:f?.feature??null,selectionPoint:f?.point??null,onSelect:we,onDegrade:Ge,apiRef:D})})}):null,!fe&&!de?l.jsx(In,{progress:o.progress,mode:e}):null,fe&&!de&&!w?l.jsx(In,{progress:1,mode:e}):null,de?l.jsx(Lt,{mode:e}):null]}),!de&&fe?l.jsxs(l.Fragment,{children:[F?l.jsxs(l.Fragment,{children:[l.jsxs("label",{className:"earth-jump glass",children:[l.jsx("span",{children:"JUMP TO"}),l.jsxs("select",{value:"",onChange:B=>{re(B.target.value),B.target.value=""},"aria-label":"Jump to a country",children:[l.jsx("option",{value:"",children:"Country / region"}),pa.map(B=>l.jsx("option",{value:B.admin,children:B.label},B.admin))]})]}),l.jsxs("div",{className:"earth-controls glass",role:"group","aria-label":"Earth view controls",children:[l.jsx("button",{type:"button",className:"icon-button",onClick:()=>D.current?.zoomBy(-.28),"aria-label":"Zoom in",children:l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M12 5v14M5 12h14"})})}),l.jsx("button",{type:"button",className:"icon-button",onClick:()=>D.current?.zoomBy(.28),"aria-label":"Zoom out",children:l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M5 12h14"})})}),l.jsx("button",{type:"button",className:"icon-button",onClick:N,"aria-label":"Reset to global view",children:l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M4 11a8 8 0 1 1 2.34 6.66M4 4v7h7"})})}),l.jsx("button",{type:"button",className:`icon-button ${T?"is-active":""}`,onClick:()=>P(B=>!B),"aria-label":T?"Stop globe rotation":"Start globe rotation","aria-pressed":T,disabled:n,children:l.jsxs("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:[l.jsx("circle",{cx:"12",cy:"12",r:"4.2"}),l.jsx("ellipse",{cx:"12",cy:"12",rx:"9",ry:"3.6",transform:"rotate(-22 12 12)"})]})}),e==="inline"&&s?l.jsxs("button",{type:"button",className:"earth-explore-button",onClick:s,children:[l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M8 3H3v5M16 3h5v5M8 21H3v-5M16 21h5v-5"})}),"Explore"]}):null]})]}):s?l.jsxs("button",{type:"button",className:"earth-mobile-explore",onClick:s,children:[l.jsx("span",{className:"hud-dot"}),"Explore Earth full screen",l.jsx("svg",{viewBox:"0 0 24 24","aria-hidden":"true",children:l.jsx("path",{d:"M5 12h14M13 6l6 6-6 6"})})]}):null,l.jsx(qt,{children:f?l.jsx(ma,{selected:f,onReset:N},ar(f.feature)):null}),l.jsx(qt,{children:m?l.jsx(On.div,{className:"earth-notice glass",initial:{opacity:0,y:10},animate:{opacity:1,y:0},exit:{opacity:0,y:8},role:"status",children:m}):null})]}):null,de?l.jsxs("div",{className:"earth-error-panel glass",children:[l.jsx("h3",{children:"3D view unavailable."}),l.jsx("p",{children:ke}),l.jsxs("div",{className:"earth-error-actions",children:[l.jsx("button",{type:"button",className:"btn btn-primary btn-sm",onClick:a,children:"Retry 3D"}),e==="inline"&&s?l.jsx("button",{type:"button",className:"btn btn-ghost btn-sm",onClick:s,children:"View static Earth"}):null]})]}):null]})}function Ea(e){const[t,n]=h.useState(0),r=h.useMemo(vr,[]),s=zn("(max-width: 900px)"),i=e.mode;return r?l.jsx(ga,{...e,onRetry:()=>n(a=>a+1)},t):l.jsxs("div",{className:`earth-experience ${i} no-webgl`,children:[l.jsx(Lt,{mode:i}),l.jsxs("div",{className:"earth-error-panel glass",children:[l.jsx("h3",{children:"3D view unavailable."}),l.jsx("p",{children:"This browser does not expose WebGL. All page content, navigation and the Windows download remain fully available."}),i==="inline"&&s&&e.onExplore?l.jsx("button",{type:"button",className:"btn btn-primary btn-sm",onClick:e.onExplore,children:"Open Earth view"}):null]})]})}export{Ea as EarthExperience,Ea as default};
