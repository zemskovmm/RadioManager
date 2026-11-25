const fs = require('fs');
const path = require('path');
const {chromium} = require('../../.local/browser-tools/node_modules/playwright');
const fixturePath=process.argv[2], f=JSON.parse(fs.readFileSync(fixturePath));
let checks=0;
function check(value,label) { if(!value) throw new Error(label); checks++; }
(async()=>{
 const browser=await chromium.launch({executablePath:process.env.PLAYWRIGHT_CHROMIUM_EXECUTABLE || (fs.existsSync('/Applications/Google Chrome.app/Contents/MacOS/Google Chrome') ? '/Applications/Google Chrome.app/Contents/MacOS/Google Chrome' : undefined),headless:true});
 try {
 const context=await browser.newContext({ignoreHTTPSErrors:true,viewport:{width:1512,height:982}});
 const unexpectedNetwork=[];
 await context.route('**/*',route=>{
   const origin=new URL(route.request().url()).origin;
   if(origin===f.origin)return route.continue();
   unexpectedNetwork.push(origin);return route.abort();
 });
 const page=await context.newPage();page.setDefaultTimeout(10000);
 const evidence=path.resolve(process.env.RADIOMANAGER_UI_EVIDENCE || '.AI/artifacts/presenter-ui-redesign/browser');
 fs.mkdirSync(evidence,{recursive:true});
 const layouts=[];
 async function openActions() {
  const menu=page.locator('.topic-actions');
  if(await menu.evaluate(e=>e.tagName==='DETAILS'&&!e.open)) await menu.locator('summary').click();
 }
 async function topicAction(name) { await openActions(); await page.getByRole('button',{name,exact:true}).click(); }
 async function moveTo(destination,name='Move') { await openActions(); await page.locator('#move-destination').selectOption(destination); await page.getByRole('button',{name,exact:true}).click(); }
 async function captureLayout(width,height,name) {
  await page.setViewportSize({width,height});
  await page.waitForFunction(({width,height})=>innerWidth===width&&innerHeight===height,{width,height});
  await page.evaluate(()=>document.fonts.ready);
  await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
  const result=await page.evaluate(()=>{
   const box=e=>{const r=e.getBoundingClientRect();return{x:r.x,y:r.y,width:r.width,height:r.height,right:r.right,bottom:r.bottom};};
   const zones=Object.fromEntries(['navigation','feed','editor','context'].map(c=>[c,box(document.querySelector('.'+c))]));
   const overflow=[...document.querySelectorAll('button,input,select,textarea,summary,a,audio,img')].filter(e=>{
    if(!e.checkVisibility())return false;
    const r=e.getBoundingClientRect();return r.width>0&&(r.x < -1 || r.right > innerWidth+1);
   }).map(e=>({element:e.tagName,id:e.id,box:box(e)}));
   return{width:innerWidth,height:innerHeight,documentWidth:document.documentElement.scrollWidth,zones,overflow,
    heading:box(document.querySelector('.editor-heading')),note:box(document.querySelector('#final-content')||document.querySelector('.preview')),
    search:box(document.querySelector('#search-query'))};
  });
  layouts.push(result);
  await page.screenshot({path:path.join(evidence,name+'.png'),fullPage:true});
  fs.writeFileSync(path.join(evidence,'layout-results.json'),JSON.stringify(layouts,null,2));
  check(result.documentWidth<=width+1&&result.overflow.length===0,'no horizontal clipping at '+width+'×'+height+': '+JSON.stringify(result.overflow));
  if(width>=1280) {
   const z=result.zones;
   check(z.navigation.x<z.feed.x&&z.feed.right<=z.editor.x+1&&z.editor.right<=z.context.x+1&&z.editor.width>z.feed.width&&z.editor.width>z.context.width,'four nonoverlapping desktop zones with editor priority at '+width);
   check(result.note.y-result.heading.bottom<150,'secondary controls do not displace the presenter text at '+width);
  }
  check(result.search.height>=30,'search is a properly sized control at '+width);
 }
 const errors=[];page.on('pageerror',e=>errors.push(e.message));
 const anonymous=await context.request.get(f.origin+`/topics/${f.topic}/attachments/${f.image}`,{maxRedirects:0});
 check(anonymous.status()===302,'anonymous attachment blocked');
 const leadUrl=f.readyUrl;
 check(leadUrl===new URL('/?topic='+f.historyTopic,f.origin).href,'generated link targets the exact historical Topic');
 async function startLeadSignIn(session,code) {
  const entry=await session.request.get(leadUrl,{maxRedirects:0});
  check(entry.status()===302 && !(await entry.text()).includes('Historical programme item'),'anonymous lead link challenges without Topic data');
  const login=new URL(entry.headers().location,f.origin);
  check(login.origin===f.origin && login.pathname==='/auth/sign-in' && login.searchParams.get('ReturnUrl')===leadUrl.slice(f.origin.length),'challenge retains exact local lead URL');
  const start=await session.request.get(login.href,{maxRedirects:0});
  const challenge=new URL(start.headers().location);
  check(start.status()===302 && challenge.hostname==='accounts.google.com' && challenge.searchParams.get('redirect_uri')===f.origin+'/signin-google','real Google challenge with exact callback');
  const state=challenge.searchParams.get('state');
  check(state && state.length>20,'real protected OAuth state');
  return f.origin+'/signin-google?'+new URLSearchParams({code,state});
 }
 const outsider=await browser.newContext({ignoreHTTPSErrors:true});
 try {
  const denied=await outsider.request.get(await startLeadSignIn(outsider,'outsider'),{maxRedirects:0});
  check(denied.status()===302 && denied.headers().location==='/auth/denied' && !(await outsider.cookies(f.origin)).some(c=>c.name==='__Host-RadioManager'),'unapproved Google identity gets no session even with the exact link');
  const retried=await outsider.request.get(leadUrl,{maxRedirects:0});
  check(retried.status()===302 && !(await retried.text()).includes('Historical programme item'),'denied identity still gets no Topic data');
 } finally {await outsider.close();}
 await page.goto(await startLeadSignIn(context,'controlled-code'));
 await page.waitForSelector('.console[data-interactive="true"]');
 check(page.url()===leadUrl && (await context.cookies(f.origin)).some(c=>c.name==='__Host-RadioManager' && c.secure && c.httpOnly),'approved Google callback returns to the exact lead URL with a real session');
 const linkedCard=page.locator(`.topic-card.selected[data-topic-id="${f.historyTopic}"]`);
 await linkedCard.waitFor();
 check(await page.locator('#topic-title').inputValue()==='Historical programme item' && (await page.locator('.topic-meta').innerText()).includes('01 Nov 2026'),'hydrated MySQL lead link selects the exact Topic in history');
 const opened=path.join(path.dirname(fixturePath),'assert-opened'); fs.writeFileSync(opened,'');
 for(let i=0;i<100&&!fs.existsSync(opened+'-done');i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(opened+'-done'),'opening the linked Topic leaves its stored record unchanged');
 await page.locator('#topic-title').fill('Keep this lead draft');
 await page.getByRole('button',{name:'Discard changes',exact:true}).waitFor();
 await page.evaluate(url=>Blazor.navigateTo(url),f.inboxUrl);
 await page.getByRole('status').filter({hasText:'Finish the current action or discard edits'}).waitFor();
 check(await linkedCard.count()===1 && await page.locator('#topic-title').inputValue()==='Keep this lead draft','interactive query change cannot replace an unsaved draft or selection');
 await page.getByRole('button',{name:'Discard changes',exact:true}).click();
 await page.getByText(/Changes discarded/).waitFor();
 check(await linkedCard.count()===1 && await page.locator('#topic-title').inputValue()==='Historical programme item','discard does not automatically reopen the blocked link');
 for(const [url,notice] of [[new URL('/?topic=not-a-guid',f.origin).href,'This lead link is invalid.'],[f.missingUrl,'This topic no longer exists. Search again.']]) {
  await page.goto(url);
  await page.getByText(notice,{exact:true}).waitFor();
  check(await page.locator('.topic-card.selected, #topic-title').count()===0,'no unrelated Topic selected by a bad link: '+notice);
 }
 await page.goto(f.origin);await page.waitForSelector('.location-header h1');
 await page.waitForSelector('.console[data-interactive="true"]');
 // Wait for the interactive circuit: an actual state-changing event must produce its expected view.
 async function location(name) {await page.getByRole('button',{name,exact:true}).click(); await page.waitForFunction(t=>document.querySelector('.location-header h1')?.textContent===t,name); await page.waitForFunction(()=>document.querySelector('.feed')?.getAttribute('aria-busy')==='false');}
 check(await page.getByText('This week’s programme',{exact:true}).count()===1 && await page.locator('.topic-card.selected').count()===0 && await page.locator('.location-header h1').innerText()==='Current episode','plain root opens persisted current contents without selecting a Topic');
 check(await page.locator('.topbar .profile').getByText('Team Presenter').count()===1 && await page.locator('.topbar .profile').getByRole('button',{name:'Sign out'}).count()===1,'profile and sign-out in upper area');
 check(await page.locator('.navigation .settings').getByText('Settings',{exact:true}).count()===1,'labelled settings in navigation');
 check(await page.locator('.navigation .nav-row svg').count()>=6,'navigation uses consistent outline icons');
 const placement=await page.evaluate(()=>{const nav=document.querySelector('.navigation').getBoundingClientRect(), settings=document.querySelector('.settings').getBoundingClientRect();return {bottom:nav.bottom-settings.bottom};});
 check(placement.bottom<40,'settings at navigation bottom');
 const toggle=page.locator('.settings').getByRole('button',{name:'Hide context'});
 check(await toggle.getAttribute('aria-expanded')==='true','context initially expanded'); await toggle.click(); await page.waitForSelector('.columns.context-hidden');
 check(await page.locator('.context').count()===0 && await page.locator('.settings').getByRole('button',{name:'Show context'}).getAttribute('aria-expanded')==='false','settings collapses context');
 await page.locator('.settings').getByRole('button',{name:'Show context'}).click(); await page.waitForSelector('.context');
 check(await page.locator('.context').count()===1 && await page.locator('.settings').getByRole('button',{name:'Hide context'}).getAttribute('aria-expanded')==='true','settings restores context');

 async function search(q) { await page.locator('#search-query').fill(q); await page.locator('.search-form').evaluate(e=>e.requestSubmit()); await page.waitForFunction(q=>document.querySelector('.search-results strong')?.textContent==='Search: '+q && document.querySelector('.search-results')?.getAttribute('aria-busy')==='false',q); }
 if (f.hybrid) {
  const dir=path.dirname(fixturePath);
  await search('semanticunrelated');
  check(await page.locator('.search-result').filter({hasText:'Topic: Historical programme item'}).count()===1,'semantic-only Topic retrieved');
  check(await page.locator('.search-result').filter({hasText:'Episode: November stories'}).count()===1,'semantic-only Episode retrieved');
  check(await page.locator('.search-result').filter({hasText:'Topic: Historical programme item'}).getByText('Semantic match').count()===1,'semantic-only label');
  await page.locator('#search-query').fill('slowsemantic'); await page.locator('.search-form').evaluate(e=>e.requestSubmit());
  for(let i=0;i<200&&!fs.existsSync(path.join(dir,'slow-entered'));i++) await new Promise(r=>setTimeout(r,25));
  check(fs.existsSync(path.join(dir,'slow-entered')),'earlier search deliberately stalled');
  await search('semanticnewer'); fs.writeFileSync(path.join(dir,'slow-release'),''); await page.waitForTimeout(500);
  check((await page.locator('.search-results strong').first().innerText())==='Search: semanticnewer','late earlier search cannot replace newer result');
  fs.writeFileSync(path.join(dir,'stale-edit'),'');
  for(let i=0;i<200&&!fs.existsSync(path.join(dir,'stale-edit-done'));i++) await new Promise(r=>setTimeout(r,25));
  await search('semanticunrelated');
  check(await page.locator('.search-result').filter({hasText:'Changed stale fixture'}).count()===0 && (await page.locator('.search-results').innerText()).includes('stale evidence was excluded'),'stale vector rejected');
  fs.writeFileSync(path.join(dir,'bulk-create'),'');
  for(let i=0;i<400&&!fs.existsSync(path.join(dir,'bulk-create-done'));i++) await new Promise(r=>setTimeout(r,25));
  check(fs.existsSync(path.join(dir,'bulk-create-done')),'bounded pagination fixture created');
  await search('paginationfixture');
  check(await page.locator('.search-result').count()===25,'first bounded page');
  for(let i=0;i<3;i++) { await page.locator('.search-results').getByRole('button',{name:'Next'}).click(); await page.getByText(`Results ${26+i*25}–${50+i*25}`).waitFor(); }
  check(await page.locator('.search-result').count()===25 && await page.locator('.search-results').getByRole('button',{name:'Next'}).isDisabled() && (await page.locator('.search-results').innerText()).includes('limited to 100'),'last bounded page');
  fs.writeFileSync(path.join(dir,'bulk-delete'),'');
  for(let i=0;i<400&&!fs.existsSync(path.join(dir,'bulk-delete-done'));i++) await new Promise(r=>setTimeout(r,25));
  check(fs.existsSync(path.join(dir,'bulk-delete-done')),'pagination fixture deleted');
  await page.locator('.search-result').first().click();
  check((await page.locator('.notice').first().innerText()).includes('no longer exists'),'deleted result handled safely');
  fs.writeFileSync(path.join(dir,'embedding-outage'),'');
  await search('news.example');
  check(await page.locator('.search-result').count()>0 && (await page.locator('.search-results').innerText()).includes('semantic search unavailable'),'outage falls back to source text');
 }
 await search('November stories');
 check(await page.locator('.search-result').filter({hasText:'Episode: November stories'}).count()===1,'episode result identified');
 await page.locator('.search-result').filter({hasText:'Episode: November stories'}).click();
 await page.locator(`.topic-card[data-topic-id="${f.historyTopic}"]`).waitFor(); check((await page.locator('.location-header h1').innerText()).includes('01 Nov 2026'),'episode result opens ordered contents');
 await search('Historical programme item'); check(await page.locator('.search-result').count()>0,'historical text search');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'search-move'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'search-move-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'search-move-done')),'search result moved concurrently');
 await page.locator('.search-result').filter({hasText:'Topic: Historical programme item'}).click();
 await page.waitForFunction(()=>document.querySelector('#topic-title')?.value==='Renamed programme item');
 check((await page.locator('.topic-meta').innerText()).includes('Review'),'stale search result opens actual moved location');
 const reopened=await context.newPage();
 try {
  await reopened.goto(leadUrl);
  await reopened.waitForSelector('.console[data-interactive="true"]');
  await reopened.locator(`.topic-card.selected[data-topic-id="${f.historyTopic}"]`).waitFor();
  check(await reopened.locator('#topic-title').inputValue()==='Renamed programme item' && await reopened.locator('.location-header h1').innerText()==='Review','same generated lead link selects renamed Topic after move from history to Review');
 } finally {await reopened.close();}
 fs.writeFileSync(path.join(path.dirname(fixturePath),'search-restore'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'search-restore-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'search-restore-done')),'historical fixture restored');
 await page.locator('.search-result').filter({hasText:'Topic: Historical programme item'}).click(); await page.waitForFunction(()=>document.querySelector('.topic-meta')?.textContent.includes('01 Nov 2026'));
 check((await page.locator('.topic-meta').innerText()).includes('01 Nov 2026'),'search opens historical topic location');
 await page.locator('#topic-title').fill('Draft protected'); await page.waitForFunction(()=>document.querySelector('.search-result')?.disabled); check(await page.locator('.search-result').first().isDisabled(),'search navigation protects draft'); await page.getByRole('button',{name:'Discard changes'}).click();
 await page.locator('#search-query').fill('Historical programme item'); await page.locator('.search-form').evaluate(e=>e.requestSubmit());
 await search('noexistencezzzz'); await page.waitForTimeout(300);
 check((await page.locator('.search-results strong').first().innerText())==='Search: noexistencezzzz','newer overlapping search remains displayed');
 check(await page.getByText('No matches found.').count()===1,'empty search');
 await search('news.example'); check(await page.locator('.search-result').count()>0,'source link text search');
 await page.locator('.search-results').getByRole('button',{name:'Close'}).click();
 await location('Current episode');
 await page.getByRole('button',{name:/01 Nov 2026/}).click();await page.getByText('Historical programme item',{exact:true}).waitFor();checks++;
 for(const name of ['Raw Input','AI Processing','Inbox','Review','Duplicates','Parsing Errors']) {
   await location(name);check(await page.locator('.topic-card').count()===1,'actual '+name+' feed');
 }
 await location('AI Processing');await page.locator('.topic-card').click();await page.locator('#topic-title').waitFor();
 check(await page.locator('#topic-title').isDisabled() && await page.locator('#final-content').isDisabled(),'processing fields read-only');
 check(await page.getByRole('button',{name:'Insert into text'}).first().isDisabled(),'source insertion disabled during processing');
 check(await page.locator('.preparation-facts').getByText('Acquired',{exact:true}).count()===1 && await page.locator('.preparation-facts').getByText('Attempt 1',{exact:true}).count()===1,'real processing diagnostics');
 await page.getByText('Workflow diagnostics',{exact:true}).click();check(await page.getByText('Failures: 0',{exact:true}).count()===1,'expand actual details');
 await location('Inbox');await page.locator('.topic-card').click();await page.locator('#topic-title').waitFor();
 check(await page.locator('.original').evaluate(e=>e.open)===false,'original initially collapsed');
 check(await page.locator('details.topic-actions').count()===1 && !await page.locator('details.topic-actions').evaluate(e=>e.open),'secondary topic actions are initially collapsed, not mixed into the editor');
 await page.locator('.topic-actions summary').focus(); await page.keyboard.press('Enter');
 check(await page.getByRole('button',{name:'Add to current episode',exact:true}).isVisible(),'secondary actions open from the keyboard');
 await page.locator('.topic-actions summary').press('Enter');
 check(!await page.locator('.topic-actions').evaluate(e=>e.open),'secondary actions close from the keyboard');
 await page.locator('.settings').getByRole('button',{name:'Hide context'}).click();
 await openActions(); check(await page.getByRole('button',{name:'Add to current episode',exact:true}).isVisible() && await page.locator('#move-destination').isVisible(),'all topic actions remain reachable when context is hidden');
 await page.locator('.topic-actions summary').click();
 await page.locator('.settings').getByRole('button',{name:'Show context'}).click();
 const oldFinal=await page.locator('#final-content').inputValue(); await page.getByRole('button',{name:'Insert into text'}).first().click();
 await page.waitForFunction(()=>document.querySelector('#final-content')?.value.includes('[Source link](')); check((await page.locator('#final-content').inputValue()).includes('[Source link](https://news.example/story)'),'link inserted in local draft');
 await page.getByRole('button',{name:'Discard changes'}).click(); await page.waitForFunction(v=>document.querySelector('#final-content')?.value===v,oldFinal); check(await page.locator('#final-content').inputValue()===oldFinal,'discard removes unsaved insertion');
 await page.getByRole('button',{name:'Insert into text'}).first().click(); await page.getByRole('button',{name:'Save',exact:true}).click();
 await page.getByText('Saved. Manual edits do not start AI processing.',{exact:true}).waitFor();
 await page.getByRole('button',{name:'Refresh',exact:true}).click(); await page.locator('.topic-card').click();
 await page.waitForFunction(()=>document.querySelector('#final-content')?.value.includes('[Source link](https://news.example/story)'));
 check((await page.locator('#final-content').inputValue()).includes('[Source link](https://news.example/story)'),'saved insertion persists after reload');
 check(await page.locator('.topic-meta').innerText().then(t=>t.includes('Inbox')),'actual topic location');
 await page.getByRole('button',{name:'Preview',exact:true}).click();await page.locator('.preview').waitFor();
 check(await page.locator('.preview h2').innerText()==='Programme notes','heading markdown');
 check(await page.locator('.preview strong').innerText()==='factual','emphasis markdown');
 check(await page.locator('.preview script').count()===0 && await page.evaluate(()=>window.pwned)===undefined,'raw HTML inert');
 check(await page.locator('.preview a[href^="javascript:"]').count()===0,'dangerous scheme inert');
 check(await page.locator('.preview a[href="https://news.example/story"]').first().getAttribute('rel')==='noopener noreferrer','safe actual link');
 const attachment=await context.request.get(f.origin+`/topics/${f.topic}/attachments/${f.image}`);
 check(attachment.status()===200 && attachment.headers()['content-type']==='image/png','protected image content type');
 check(attachment.headers()['cache-control']==='no-store','attachment no-store');
 const mismatch=await context.request.get(f.origin+`/topics/00000000-0000-0000-0000-000000000000/attachments/${f.image}`);
 check(mismatch.status()===404,'attachment must belong to topic');
 const unsafe=await context.request.get(f.origin+`/topics/${f.topic}/attachments/${f.unsafeFile}`);
 check(unsafe.headers()['content-type']==='application/octet-stream' && unsafe.headers()['content-disposition'].includes('attachment'),'HTML forced download');
 check(await page.locator('audio').count()===1 && await page.locator('.attachment img').count()===1,'retained original image and voice render');
 await page.waitForFunction(()=>document.querySelector('.attachment img')?.naturalWidth>0);checks++;
 await page.locator('audio').evaluate(a=>{a.preload='auto';a.load();});
 await page.waitForFunction(()=>document.querySelector('audio')?.duration===1);checks++;
 await page.locator('audio').evaluate(a=>{a.muted=true;return a.play();});await page.waitForFunction(()=>document.querySelector('audio')?.currentTime>0);checks++;
 const boxes=await page.evaluate(()=>Object.fromEntries(['navigation','feed','editor','context'].map(c=>{const r=document.querySelector('.'+c).getBoundingClientRect();return[c,{x:r.x,width:r.width}]})));
 check(boxes.editor.width>boxes.feed.width && boxes.editor.width>boxes.context.width && boxes.navigation.x<boxes.feed.x && boxes.feed.x<boxes.editor.x && boxes.editor.x<boxes.context.x,'four desktop zones with central priority');
 await page.getByRole('button',{name:'Edit',exact:true}).click();
 await page.locator('#topic-title').fill('Edited programme headline');
 await page.locator('#final-content').fill('## Edited article\nA saved **fact**.');
 check(await page.getByRole('button',{name:'Raw Input',exact:true}).isDisabled(),'draft prevents navigation');
 await openActions();
 check(await page.getByRole('button',{name:'Add to current episode'}).isDisabled(),'draft prevents topic actions');
 await page.getByRole('button',{name:'Refresh',exact:true}).isDisabled().then(v=>check(v,'draft prevents refresh'));
 await page.getByText('Original material · comparison and correction',{exact:true}).click();await page.locator('#original-content').fill('Corrected original https://news.example/story');
 await page.getByRole('button',{name:'Save',exact:true}).click();await page.getByText('Saved. Manual edits do not start AI processing.',{exact:true}).waitFor();checks++;
 await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.locator('.topic-card').click();await page.locator('#topic-title').waitFor();
 check(await page.locator('#topic-title').inputValue()==='Edited programme headline','saved title reloads from MySQL');
 check(await page.locator('#final-content').inputValue()==='## Edited article\nA saved **fact**.','saved final reloads');
 if(await page.locator('.topic-actions').evaluate(e=>e.open)) await page.locator('.topic-actions summary').click();
 await page.getByRole('button',{name:'Preview',exact:true}).click();
 for(const [width,height,name] of [[1512,982,'desktop-wide'],[1280,800,'desktop-compact'],[1024,768,'small-desktop'],[768,1024,'tablet'],[390,844,'phone']]) await captureLayout(width,height,name);
 await page.setViewportSize({width:1512,height:982});
 await page.waitForFunction(()=>innerWidth===1512&&innerHeight===982);
 await page.evaluate(()=>new Promise(resolve=>requestAnimationFrame(()=>requestAnimationFrame(resolve))));
 await page.screenshot({path:f.screenshot,fullPage:true});
 await page.getByRole('button',{name:'Edit',exact:true}).click();
 const preservedFinal=await page.locator('#final-content').inputValue();
 await page.locator('#final-content').fill(Array.from({length:60},(_,i)=>`Paragraph ${i+1}: a long presenter note preserves editing controls and source context.`).join('\n\n'));
 await page.locator('#final-content').evaluate(e=>e.scrollTop=e.scrollHeight);
 await page.locator('.editor').evaluate(e=>e.scrollTop=e.scrollHeight);
 const longNote=await page.evaluate(()=>{const note=document.querySelector('#final-content'),save=document.querySelector('.editor-heading .primary').getBoundingClientRect(),context=document.querySelector('.context').getBoundingClientRect();return{scrolled:note.scrollTop>0,saveVisible:save.top>=0&&save.bottom<=innerHeight,contextVisible:context.top>=0&&context.bottom<=innerHeight+1};});
 check(longNote.scrolled&&longNote.saveVisible&&longNote.contextVisible,'long-note scrolling retains Save and context');
 await page.getByRole('button',{name:'Discard changes',exact:true}).click();
 await page.waitForFunction(value=>document.querySelector('#final-content')?.value===value,preservedFinal);
 check(await page.locator('#final-content').inputValue()===preservedFinal,'layout checks preserve the saved note');
 await page.locator('.editor').evaluate(e=>e.scrollTop=0);
 // Revision conflict driven by a different backend writer while browser retains the observed version.
 fs.writeFileSync(path.join(path.dirname(fixturePath),'concurrent-save'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'concurrent-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'concurrent-done')),'concurrent backend writer completed');
 await page.locator('#topic-title').fill('Keep this unsaved draft');await page.getByRole('button',{name:'Save',exact:true}).click();
 await page.getByText(/This topic changed elsewhere/).waitFor();
 check(await page.locator('#topic-title').inputValue()==='Keep this unsaved draft','stale revision keeps draft');
 await page.getByRole('button',{name:'Discard changes',exact:true}).click();await page.getByRole('button',{name:'Refresh',exact:true}).click();await page.locator('.topic-card').click();
 await page.waitForFunction(()=>document.querySelector('#topic-title')?.value==='Concurrent title');checks++;
 fs.writeFileSync(path.join(path.dirname(fixturePath),'processing-move'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'processing-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'processing-done')),'topic moved to processing concurrently');
 await page.locator('#topic-title').fill('Draft while processing started');await page.getByRole('button',{name:'Save',exact:true}).click();
 await page.getByText(/This topic is now in AI Processing/).waitFor();
 check(await page.locator('#topic-title').inputValue()==='Draft while processing started','processing prohibition keeps unsaved draft');
 await page.getByRole('button',{name:'Discard changes',exact:true}).click();
 await search('This week’s programme');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'rollover'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'rollover-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'rollover-done')),'current rollover completed');
 await page.locator('.search-result').filter({hasText:'Topic: This week’s programme'}).click();
 await page.waitForFunction(()=>document.querySelector('#topic-title')?.value==='This week’s programme');
 check(!(await page.locator('.topic-meta').innerText()).includes('Current episode') && await page.locator('.episode-history .nav-row.active').count()===1,'stale current result opens historical episode after rollover');
 await page.locator('.search-results').getByRole('button',{name:'Close'}).click();
 await location('Current episode');await page.getByText('No topics here yet.',{exact:true}).waitFor();
 check(await page.locator('.episode-meta').innerText().then(t=>t.includes('empty')),'virtual successor renders without insertion');
 check(await page.locator('.episode-history .nav-row').count()===2,'every historical identity has a row');
 await location('Review'); await page.locator('.topic-card').click();
 await topicAction('Accept news'); await page.getByText('Action completed. The view has been refreshed.').waitFor();
 check((await page.locator('.topic-meta').innerText()).includes('Inbox'),'accept moves review topic to Inbox');
 await moveTo('folder:Review'); await page.getByText('Action completed. The view has been refreshed.').waitFor();
 await topicAction('Reject as duplicate'); await page.waitForFunction(()=>document.querySelector('.location-header h1')?.textContent==='Duplicates');
 check((await page.locator('.topic-meta').innerText()).includes('Duplicates'),'reject moves review topic to Duplicates');
 // A stale current-slot action must not follow rollover to the successor.
 const movedId=await page.locator('.topic-card.selected').getAttribute('data-topic-id');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'action-rollover'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'action-rollover-done'));i++) await new Promise(r=>setTimeout(r,100));
 await moveTo('current');
 await page.getByText(/topic or episode changed elsewhere/).waitFor(); checks++;
 await page.getByRole('button',{name:'Refresh',exact:true}).click(); await page.locator(`.topic-card[data-topic-id="${movedId}"]`).click();
 fs.writeFileSync(path.join(path.dirname(fixturePath),'action-stale-id'),movedId); fs.writeFileSync(path.join(path.dirname(fixturePath),'action-stale'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'action-stale-done'));i++) await new Promise(r=>setTimeout(r,100));
 await moveTo('current'); await page.getByText(/topic or episode changed elsewhere/).waitFor(); checks++;
 await page.getByRole('button',{name:'Refresh',exact:true}).click(); await page.locator(`.topic-card[data-topic-id="${movedId}"]`).click();
 await moveTo('current'); await page.waitForFunction(()=>document.querySelector('.location-header h1')?.textContent==='Current episode');
 check(await page.locator(`.topic-card[data-topic-id="${movedId}"]`).count()===1,'current movement retains one identity');
 await moveTo('episode:'+f.historical); await page.locator(`.topic-card[data-topic-id="${f.historyTopic}"]`).waitFor();
 check(await page.locator(`.topic-card[data-topic-id="${movedId}"]`).count()===1,'historical movement retains one identity');
 const beforeOrder=await page.locator('.topic-card').evaluateAll(es=>es.map(e=>e.dataset.topicId));
 await page.getByRole('button',{name:'Move Concurrent action title up'}).click(); await page.getByText('Order saved.').waitFor();
 await page.getByRole('button',{name:'Refresh',exact:true}).click();
 const afterOrder=await page.locator('.topic-card').evaluateAll(es=>es.map(e=>e.dataset.topicId));
 check(beforeOrder.join(',')!==afterOrder.join(',') && afterOrder[0]===movedId,'historical ordering persists');
 await page.getByRole('button',{name:'Remove Concurrent action title to Inbox'}).click(); await page.getByText('Topic moved to Inbox.').waitFor();
 check(await page.locator(`.topic-card[data-topic-id="${movedId}"]`).count()===0,'historical removal persists');
 await page.locator(`.topic-card[data-topic-id="${f.historyTopic}"]`).click(); await topicAction('Regenerate: clear FinalContent and start AI'); await page.waitForFunction(()=>document.querySelector('.location-header h1')?.textContent==='AI Processing');
 check(await page.locator('#final-content').inputValue()==='' && await page.locator('#topic-title').inputValue()==='Historical programme item','regeneration clears final and preserves title');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'claim-regenerated'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'claim-regenerated-done'));i++) await new Promise(r=>setTimeout(r,100));
 await moveTo('folder:Inbox','Move and cancel AI'); await page.waitForFunction(()=>document.querySelector('.location-header h1')?.textContent==='Inbox');
 check(await page.locator('#topic-title').inputValue()==='Historical programme item','movement cancels active processing and preserves title');
 await location('Parsing Errors'); await page.locator('.topic-card').click(); await topicAction('Retry AI'); await page.getByText('Action completed. The view has been refreshed.').waitFor();
 check((await page.locator('.topic-meta').innerText()).includes('Raw Input'),'retry returns to Raw Input');
 await location('AI Processing'); await page.locator(`.topic-card[data-topic-id="${f.active}"]`).click(); await topicAction('Stop AI'); await page.getByText('Action completed. The view has been refreshed.').waitFor();
 check((await page.locator('.topic-meta').innerText()).includes('Raw Input'),'stop returns to Raw Input');
 // Episode controls operate against the real database and preserve drafts.
 await location('Current episode');
 // Empty the current slot, then explicitly create and edit its successor.
 await page.getByLabel('Episode aired').check(); await page.getByRole('button',{name:'Save episode'}).click();
 await page.getByText('Episode aired. A new current episode is ready.').waitFor();
 check(await page.getByText('Virtual empty episode').count()===1,'airing rolls over immediately');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'episode-rollover'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'episode-rollover-done'));i++) await new Promise(r=>setTimeout(r,100));
 await page.getByRole('button',{name:'Create empty episode'}).click(); await page.getByText(/current episode changed elsewhere/).waitFor(); checks++;
 await page.getByRole('button',{name:'Refresh',exact:true}).click();
 await page.getByRole('button',{name:'Create empty episode'}).click(); await page.getByText('Empty episode created.').waitFor();
 check(await page.getByRole('button',{name:'Create empty episode'}).count()===0,'explicit creation persists empty slot');
 await page.locator('#episode-date').fill('2026-10-03'); await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode saved.').waitFor();
 fs.writeFileSync(path.join(path.dirname(fixturePath),'theme-null'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'theme-null-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'theme-null-done')),'untouched theme remains null in MySQL');
 await page.locator('#episode-date').fill('2026-10-04'); await page.locator('#episode-theme').fill('Temporary'); await page.locator('#episode-theme').fill('');
 check(await page.getByRole('button',{name:'Inbox',exact:true}).isDisabled(),'episode draft blocks navigation');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'episode-stale'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'episode-stale-done'));i++) await new Promise(r=>setTimeout(r,100));
 await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText(/episode changed elsewhere/).waitFor();
 check(await page.locator('#episode-date').inputValue()==='2026-10-04','stale episode retains draft');
 await page.getByRole('button',{name:'Discard changes'}).click(); await page.getByRole('button',{name:'Refresh',exact:true}).click();
 await page.locator('#episode-date').fill('2026-10-04'); await page.locator('#episode-theme').fill('Temporary'); await page.locator('#episode-theme').fill('');
 await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode saved.').waitFor();
 await page.getByRole('button',{name:'Refresh',exact:true}).click(); check(await page.locator('#episode-theme').inputValue()==='' && await page.locator('#episode-date').inputValue()==='2026-10-04','empty theme and date reload');
 fs.writeFileSync(path.join(path.dirname(fixturePath),'theme-empty'),'');
 for(let i=0;i<100&&!fs.existsSync(path.join(path.dirname(fixturePath),'theme-empty-done'));i++) await new Promise(r=>setTimeout(r,100));
 check(fs.existsSync(path.join(path.dirname(fixturePath),'theme-empty-done')),'cleared theme persists as empty in MySQL');
 await page.getByLabel('Episode aired').check(); await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode aired. A new current episode is ready.').waitFor();
 await page.getByRole('button',{name:/04 Oct 2026/}).click(); await page.waitForFunction(()=>document.querySelector('.location-header h1')?.textContent==='04 Oct 2026' && document.querySelector('.feed')?.getAttribute('aria-busy')==='false'); await page.getByLabel('Episode aired').uncheck(); await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode saved.').waitFor();
 check(await page.locator('#episode-date').inputValue()==='2026-10-04','historical unair preserves date');
 await page.getByLabel('Episode aired').check(); await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode saved.').waitFor();
 check(await page.locator('#episode-date').inputValue()==='2026-10-04','historical reair preserves date');
 await location('Current episode'); await page.getByLabel('Episode aired').check(); await page.getByRole('button',{name:'Save episode'}).click(); await page.getByText('Episode aired. A new current episode is ready.').waitFor();
 check(await page.getByText('Virtual empty episode').count()===1,'virtual empty airing succeeds');
 check(errors.length===0,'no browser errors: '+errors.join(','));
 await page.getByRole('button',{name:'Sign out',exact:true}).click();await page.getByText('Signed out.',{exact:false}).waitFor();
 check((await context.request.get(f.origin+`/topics/${f.topic}/attachments/${f.image}`,{maxRedirects:0})).status()===302,'signed-out attachments blocked');
 check((await context.request.get(leadUrl,{maxRedirects:0})).status()===302,'same generated link requires sign-in after sign-out');
 check(unexpectedNetwork.length===0,'no live identity or other third-party browser requests: '+unexpectedNetwork.join(','));
 console.log(`PASS ${checks} real Chromium presenter-console checks at 1512×982, isolated MySQL, actual OAuth cookie boundary with controlled backchannel.`);
 }finally{await browser.close();}
})().catch(e=>{console.error(e);process.exitCode=1});
