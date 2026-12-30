import{zq as mk}from"./vendor-abc.js";
var n0=0,reg=new WeakMap,other=new WeakMap;
function build(e){let t,n,r=mk((i,a,o)=>{let s=e(i,a,o);t=o.subscribe;return n={getState:o.getState,subscribe:f=>t(f)},s});return t!==void 0&&n!==void 0&&(r.subscribe=t,reg.set(t,n)),r}
var batched=(e=>e===void 0?build:build(e));
function look(e){return reg.get(e.subscribe)??e}
function unrelated(e){return other.get(e)??e}
var st=batched()((e,t)=>({messagesLocale:null,setLocaleOverride(v){e({messagesLocale:v})}}));
export{st as S,look as U,unrelated as X};
