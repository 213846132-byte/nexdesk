// Local-only H.264 regression. Never requests real audio, input, or desktop capture.
import assert from 'node:assert/strict';
import {spawn} from 'node:child_process';
import {randomUUID} from 'node:crypto';
import {mkdtemp, rm, writeFile} from 'node:fs/promises';
import {createRequire} from 'node:module';
import os from 'node:os';
import path from 'node:path';
import {createInterface} from 'node:readline';
import {setTimeout as delay} from 'node:timers/promises';
import {fileURLToPath} from 'node:url';
import {NexDeskAgent} from '../apps/agent/dist/agent.js';
import {videoPacketReader} from '../apps/agent/dist/winbridge.js';
import {createLocalGateway} from '../apps/cli-mcp/dist/gateway.js';
import {createSignalingServer} from '../apps/signaling-server/dist/server.js';

const {chromium} = createRequire(new URL('../apps/desktop-ui/package.json',import.meta.url))('playwright');
const root = fileURLToPath(new URL('..',import.meta.url));
const executable = path.join(root,'native/NexDesk.WinBridge/bin/Release/net6.0-windows/NexDesk.WinBridge.exe');
const directory = await mkdtemp(path.join(os.tmpdir(),'nexdesk-multiview-'));
const ownerToken = randomUUID();
const server = createSignalingServer({host:'127.0.0.1',port:0,ownerToken,logger(){},dataDir:path.join(directory,'server')});
const gateways = [], browsers = [], sessions = [], pages = [];
const encoders = new Set();
const report = {fixture:'two desktop UI viewers, two gateways, isolated signaling and agent, hardware encoded offscreen animation',
  excluded:['real screens','physical display refresh','WAN','audio','input'],startedAt:new Date().toISOString(),
  streams:[], samples:[], errors:[], passed:false};
const job = process.argv[2];
let agent, binaryPackets=0;
function startVideo(params, onFrame) {
  const child = spawn(executable,['stream-h264','--test-pattern','true','--fps',String(params.fps),
    '--bitrate', String(params.bitrateKbps*1000)], {windowsHide:true,stdio:'pipe'});
  encoders.add(child);
  const stream = {requested:params.fps,frames:0};
  report.streams.push(stream);
  let stopping = false;
  const closed = new Promise(resolve => child.once('close', code => {
    encoders.delete(child);
    stream.exitCode=code;
    resolve();
  }));
  const stop = () => {
    if (stopping) return;
    stopping = true;
    child.stdin.end('stop\n');
    setTimeout(()=>{if(encoders.has(child))child.kill();},2000).unref();
  };
  child.stdin.on('error',stop);
  const ready = new Promise((resolve,reject)=>{
    const timeout = setTimeout(()=>{reject(Error('encoder timeout'));stop();},10000);
    child.once('close',()=>{clearTimeout(timeout);reject(Error('encoder closed'));});
    child.once('error',reject);
    const lines = createInterface({input:child.stderr});
    lines.on('line',line=>{
      let info;
      try {info=JSON.parse(line);} catch {return;}
      if (!info.ok) return;
      if (info.source!=='offscreen-pattern' || !info.hardwareMft) {stop();return reject(Error('no hardware test pattern'));}
      stream.encoder=info.encoder;
      clearTimeout(timeout);
      resolve({ok:true,codec:'h264',encoder:info.encoder,width:info.width,height:info.height,fps:info.fps,streamId:params.streamId});
    });
    const parse = videoPacketReader(packet=>{stream.frames++;onFrame(packet);});
    child.stdout.on('data',piece=>{if(!stopping)parse(piece);});
  });
  return {ready,closed,stop,keyframe:()=>!stopping && child.stdin.write('keyframe\n')};
}

async function waitFor(test, name) {
  for(let i=0;i<150;i++){if(await test())return;await delay(100);}
  throw Error('Timeout: '+name);
}
async function sample(name, viewers, ms) {
  const stats = async () => Promise.all(viewers.map(i=>pages[i].evaluate(()=>({
    draws:window.videoDraws,now:performance.now(),width:document.querySelector('canvas')?.width,
    height:document.querySelector('canvas')?.height}))));
  const before = await stats();
  const prior = binaryPackets;
  await delay(ms);
  const after = await stats();
  const draws = after.map((v,i)=>({viewer:viewers[i]+1,dimensions:[v.width,v.height],count:v.draws-before[i].draws,
    fps:+((v.draws-before[i].draws)*1000/(v.now-before[i].now)).toFixed(2)}));
  const record = {name,ms,draws,binaryPackets:binaryPackets-prior,activeEncoders:encoders.size};
  report.samples.push(record);
  console.log(JSON.stringify(record));
  assert.equal(encoders.size,viewers.length);
  assert.ok(record.binaryPackets>0);
  for (const v of draws) {
    assert.deepEqual(v.dimensions,[1920,1080]);
    assert.ok(v.fps>=25,'each viewer must sustain at least 25 painted frames per second');
  }
}
try {
  const {port} = await server.start();
  server.wss.on('connection',socket=>socket.on('message',(_data,binary)=>{if(binary)binaryPackets++;}));
  const serverUrl='ws://127.0.0.1:'+port+'/ws';
  process.env.NEXDESK_AGENT_API_PORT=process.env.NEXDESK_MESH_API_PORT=String(port);
  process.env.NEXDESK_RTC='0';
  const id='local-test-host';
  agent=new NexDeskAgent({serverUrl,ownerToken,deviceId:id,mode:'owned',deviceName:'OnlyTestPattern',
    allowAssistCode:false,localApiPort:0,directPort:-1,dataDir:path.join(directory,'agent'),bridge:{
      startVideo,async displays(){return [{index:0,primary:true,width:1920,height:1080,name:'test',x:0,y:0,refreshRate:60}]},
      startStatusBar(){return {updateActivity(){},close(){}}},
    }});
  await agent.start();
  await waitFor(()=>agent.getStatus().online,'host registration');
  for(let index=0;index<2;index++){
    process.env.NEXDESK_CONFIG_DIR=path.join(directory,'profile-'+index);
    const gateway=await createLocalGateway({port:0, host:'127.0.0.1',frontendDist:path.join(root,'apps/desktop-ui/dist'),
      config:{ownerToken,controllerId:randomUUID(),serverUrl},logger(){}});
    gateways.push(gateway);
    await gateway.client.connect();
    sessions.push(await gateway.client.connectOwned(id,['view_screen']));
    const browser=await chromium.launch({channel:'chrome',headless:true,args:['--mute-audio']});
    browsers.push(browser);
    const page=await browser.newPage();
    pages.push(page);
    page.setDefaultTimeout(15000);
    page.on('pageerror',e=>report.errors.push(e.message));
    await page.addInitScript(()=>{
      window.videoDraws=0;
      const draw=CanvasRenderingContext2D.prototype.drawImage;
      CanvasRenderingContext2D.prototype.drawImage=function(source,...rest){
        const ret=draw.call(this,source,...rest);
        if(source instanceof VideoFrame)window.videoDraws++;
        return ret;
      };
    });
    await page.goto(gateway.url,{waitUntil:'domcontentloaded'});
    await page.getByRole('button',{name:/OnlyTestPattern ·/}).click();
    await page.getByLabel('画质').selectOption('balanced');
    await waitFor(()=>page.evaluate(()=>window.videoDraws>=30),'initial frames, viewer '+index);
  }
  await sample('simultaneous', [0,1],12000);
  await pages[0].getByRole('button',{name:'断开',exact:true}).first().click();
  await waitFor(()=>encoders.size===1 && !gateways[0].client.activeSessions.length,'first viewer teardown');
  assert.equal(gateways[1].client.activeSessions[0].sessionId,sessions[1].sessionId);
  await sample('second-after-first-disconnect', [1],6500);
  await pages[1].getByRole('button',{name:'断开',exact:true}).first().click();
  await waitFor(()=>encoders.size===0,'last encoder teardown');
  assert.equal(report.errors.length,0);
  report.passed=true;
} catch(e) {
  report.errors.push(e.message);
  console.error(e.message);
  process.exitCode=1;
} finally {
  await Promise.allSettled(browsers.map(b=>b.close()));
  await Promise.allSettled(gateways.map(g=>g.close()));
  await agent?.stop();
  await server.stop();
  await rm(directory,{recursive:true,force:true});
  report.finishedAt=new Date().toISOString();
  if(job)await writeFile(job,JSON.stringify(report,null,2)+'\n');
}
