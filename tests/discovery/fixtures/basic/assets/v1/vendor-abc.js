function mk(init){let s;const l=new Set;const set=p=>{const o=s;s=Object.assign({},s,typeof p=="function"?p(s):p);for(const f of l)f(s,o)};const get=()=>s;const api={setState:set,getState:get,getInitialState:get,subscribe:f=>(l.add(f),()=>l.delete(f))};s=init(set,get,api);return api}
const create=i=>i?mk(i):mk;
const other=1;export{create as zq,other as $st};
