export type Work = {id:string;title:string;kind:string;description:string;mediaCount:number;matchCount:number;state:string;tags:string[];createdUtc:string;updatedUtc:string};
export type Media = {id:string;workId:string;title:string;relativePath:string;path:string|null;tags:string[];sha256:string|null;bytes:number};
export type Artifact = {id:string;sha256:string;bytes:number;format:string;locations:string[]};
export type Detail = {work:Work;media:Media[];artifacts:Artifact[];releases:{id:string;version:string;platform:string;language:string;edition:string;role:string}[];installations:{id:string;root:string;executable:string|null;state:string;managed:boolean}[]};
export type Job={id:string;kind:string;target:string;state:string;phase:string;error:string|null;updatedUtc:string};
type Native={postMessage(message:unknown):void;addEventListener(event:'message',callback:(event:{data:{id:string;result:unknown;error:string|null}})=>void):void};
declare global {interface Window {chrome?:{webview?:Native}}}
const pending=new Map<string,{resolve:(value:any)=>void;reject:(error:Error)=>void}>();
window.chrome?.webview?.addEventListener('message',event=>{const p=pending.get(event.data.id);if(!p)return;pending.delete(event.data.id);if(event.data.error)p.reject(new Error(event.data.error));else p.resolve(event.data.result);});
export function call<T=any>(command:string,args:unknown={}):Promise<T>{return new Promise((resolve,reject)=>{if(!window.chrome?.webview){reject(new Error('Windowsホストから起動してください。'));return;}const id=crypto.randomUUID();pending.set(id,{resolve,reject});window.chrome.webview.postMessage({id,command,args});});}
