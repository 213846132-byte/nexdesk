// Entirely synthetic input sink. Never create a real WinBridge, use a live account or target another device.
import {createRequire} from 'node:module';
import {randomUUID} from 'node:crypto';
import {mkdtemp,writeFile,rm} from 'node:fs/promises';
import {tmpdir} from 'node:os';
import path from 'node:path';
import {setTimeout as delay} from 'node:timers/promises';
import {fileURLToPath} from 'node:url';
import assert from 'node:assert/strict';
import {createLocalGateway} from '../apps/cli-mcp/dist/gateway.js';
import {NexDeskAgent} from '../apps/agent/dist/agent.js';
import {createSignalingServer} from '../apps/signaling-server/dist/server.js';

const {chromium} = createRequire(new URL('../apps/desktop-ui/package.json',import.meta.url))('playwright');
const directory = await mkdtemp(path.join(tmpdir(),'nexdesk-input-latency-'));
const ownerToken = randomUUID();
const server = createSignalingServer({host:'127.0.0.1',port:0,ownerToken,dataDir:path.join(directory,'signal'),logger(){}});
const report={startedAt:new Date().toISOString(),replyDelayMs:600,metrics:[],
  boundary:'Loopback. Real Chromium UI, gateway, signaling and agent. Synthetic JPEG and inert input sink delayed before returning its acknowledgment. No OS input or remote network.'};
let browser, gateway, agent;
const sink=[];
async function waitFor(predicate,why) {
  for(let i=0;i<180;i++) {if(predicate())return;await delay(50);}
  throw Error(why);
}

try {
  const {port}=await server.start();
  const serverUrl='ws://127.0.0.1:'+port+'/ws';
  process.env.NEXDESK_RTC='0';
  process.env.NEXDESK_CONFIG_DIR=path.join(directory,'profile');
  process.env.NEXDESK_AGENT_API_PORT=process.env.NEXDESK_MESH_API_PORT=String(port);
  browser=await chromium.launch({channel:'chrome',headless:true,args:['--mute-audio']});
  const fixture=await browser.newPage();
  const image=await fixture.evaluate(()=>{
    const c=document.createElement('canvas');
    c.width=640; c.height=360;
    const ctx=c.getContext('2d');
    ctx.fillStyle='#235d67'; ctx.fillRect(0,0,640,360);
    ctx.fillStyle='#c3e74b';ctx.fillRect(60,80,100,100);
    return c.toDataURL('image/jpeg').split(',')[1];
  });
  await fixture.close();
  const bridge={
    startStatusBar(){return {updateActivity(){},close(){}}},
    async displays(){return [{index:0,name:'Pattern',primary:true,width:640,height:360,x:0,y:0}]},
    async screenshot(){return {mimeType:'image/jpeg',width:640,height:360,base64:image}},
    async statefulInput(id,events) {
      const item={id,events,received:performance.now()};
      sink.push(item);
      if(!events.some(e=>e.kind==='probe')) await delay(report.replyDelayMs);
      item.acknowledged=performance.now();
    },
  };
  agent=new NexDeskAgent({serverUrl,ownerToken,mode:'owned',allowAssistCode:false,deviceId:'fixture',
    deviceName:'SyntheticInput',dataDir:path.join(directory,'agent'),bridge,localApiPort:0,directPort:-1});
  await agent.start();
  await waitFor(()=>agent.getStatus().online,'agent did not register');
  gateway=await createLocalGateway({config:{serverUrl,ownerToken,controllerId:randomUUID()},host:'127.0.0.1',
    port:0,frontendDist:fileURLToPath(new URL('../apps/desktop-ui/dist/',import.meta.url)),logger(){}});
  await gateway.client.connect();
  for(const pipeline of [false,true]){
    const session=await gateway.client.connectOwned('fixture',['view_screen','input_control']);
    assert.equal(session.transport,'relay');
    const page=await browser.newPage({viewport:{width:1440,height:1080}});
    page.setDefaultTimeout(10000);
    const errors=[];
    page.on('pageerror',e=>errors.push(e.message));
    if (!pipeline) await page.addInitScript(()=>{
      const RealSocket=window.WebSocket;
      window.WebSocket=class extends RealSocket {
        constructor(url,protocols) {
          if (new URL(url).pathname.endsWith('/input')) throw Error('Fixture emulates legacy Gateway');
          super(url,protocols);
        }
      };
    });
    await page.goto(gateway.url,{waitUntil:'domcontentloaded'});
    await page.getByRole('button',{name:/SyntheticInput ·/}).click();
    const canvas=page.locator('.session-stage-panel canvas');
    await canvas.waitFor();
    await waitFor(()=>sink.some(b=>b.id===session.sessionId && b.events.some(e=>e.kind==='probe')),'no stateful input probe');
    await canvas.scrollIntoViewIfNeeded();
    const box=await canvas.boundingBox();
    const x=box.x+box.width*0.32,y=box.y+box.height*0.50;
    await page.mouse.move(x,y);
    await delay(850);
    const from=sink.length;
    await page.mouse.down();
    await page.keyboard.down('Shift');
    for(let step=1;step<=32;step++) {
      await page.mouse.move(x+box.width*.01*step,y);
      await delay(22);
    }
    await page.keyboard.up('Shift');
    await page.mouse.up();
    await waitFor(()=>sink.slice(from).some(b=>b.events.some(e=>e.kind==='button'&&!e.down)),'release did not reach input sink');
    await page.evaluate(()=>window.dispatchEvent(new Event('blur')));
    await waitFor(()=>sink.slice(from).some(b=>b.events.some(e=>e.kind==='release')),'blur did not release held input');
    await delay(700);
    const runs=sink.slice(from);
    assert.ok(runs.every(b=>b.id===session.sessionId));
    assert.ok(runs[0]?.acknowledged);
    const all=runs.flatMap(b=>b.events);
    const moves=all.filter(e=>e.kind==='move');
    assert.ok(moves.every((e,i)=>!i||e.x>=moves[i-1].x));
    assert.deepEqual(all.filter(e=>e.kind==='button'||e.kind==='key').map(e=>[e.kind,e.down]),
      [['button',true],['key',true],['key',false],['button',false]]);
    const stats={mode:pipeline?'ordered-websocket':'serial-http',requestedMovePoints:32,receivedMovePoints:moves.length,
      receivedBatches:runs.length,batchesBeforeFirstReply:runs.filter(b=>b.received<runs[0].acknowledged).length,
      firstReplyMs:Math.round(runs[0].acknowledged-runs[0].received),blurRelease:all.at(-1).kind==='release',
      ordered:true};
    console.log(JSON.stringify(stats));
    report.metrics.push(stats);
    assert.deepEqual(errors,[]);
    await page.close();
    await gateway.client.disconnect(session.sessionId);
    await delay(900);
  }
  assert.equal(report.metrics[0].batchesBeforeFirstReply,1);
  assert.ok(report.metrics[1].batchesBeforeFirstReply>5);
  assert.ok(report.metrics[1].receivedMovePoints>=24 && report.metrics[1].receivedMovePoints>report.metrics[0].receivedMovePoints);
  report.passed=true;
} finally {
  await browser?.close();
  await gateway?.close();
  await agent?.stop();
  await server.stop();
  await rm(directory,{recursive:true,force:true});
  if (process.argv[2]) await writeFile(process.argv[2],JSON.stringify(report,null,2)+'\n');
}
