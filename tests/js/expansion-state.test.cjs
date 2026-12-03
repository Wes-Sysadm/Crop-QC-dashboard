const test = require('node:test');
const assert = require('node:assert/strict');
const fs = require('node:fs');
const vm = require('node:vm');
const api = require('../../src/CropQc.Web/wwwroot/js/expansion-state.js');
const url = 'https://local.invalid/Rooms/5?Facility=WP&Variety=GALA';
function fixture(entries) {
    const values = new Map();
    const storage = {getItem: k => values.get(k), setItem: (k,v) => values.set(k,v), removeItem: k => values.delete(k)};
    const sections = entries.map(([key, open]) => ({dataset:{expansionKey:key}, open,
        summary:{focus() { this.focused = true; }}, querySelector() { return this.summary; }}));
    const document = {querySelectorAll: () => sections};
    return {document, storage, sections};
}
test('real page refresh timer and manual Refresh preserve independent grower and room state', () => {
    for (const [manual, storageDisabled] of [[false,false],[true,false],[false,true],[true,true]]) {
        const f=fixture([['room-5-grower-1080',true],['room-5-grower-1110',true],['room-5-quality',true],['room-5-grower-1290',false]]);
        const next=fixture([['room-5-grower-1290',true],['room-5-quality',false],['room-5-grower-1110',false],['room-5-grower-1080',false],['room-5-grower-new',false]]);
        f.document.activeElement=f.sections[1].summary;
        let timer, click, reloads=0;
        const bar={dataset:{autoRefresh:'true',refreshIntervalSeconds:'20'},querySelector:s=>s==='[data-refresh-button]'?{addEventListener:(_,h)=>click=h}:null};
        const document={...f.document,body:{dataset:{}},addEventListener(){},querySelector:()=>null,
            querySelectorAll:s=>s==='[data-page-refresh]'?[bar]:s==="form[data-dirty='true']"?[]:f.sections};
        const window={CropQcExpansionState:api,scrollY:80,addEventListener(){},setInterval:h=>timer=h,
            location:{href:url,reload(){reloads++;api.restore(next.document,f.storage,url);}}};
        const layout=fs.readFileSync('src/CropQc.Web/Views/Shared/_Layout.cshtml','utf8').replace(/\r\n/g,'\n');
        const start=layout.indexOf('        (() => {\n            const bars');
        assert.ok(start>=0);
        vm.runInNewContext(layout.slice(start,layout.indexOf('</script>',start)),{window,document,sessionStorage:f.storage});
        if (storageDisabled) f.storage.setItem = () => { throw Error('disabled'); };
        (manual?click:timer)();
        assert.equal(reloads,1);
        if (storageDisabled) continue;
        assert.deepEqual(next.sections.map(x=>x.open),[false,true,true,true,false]);
        assert.equal(next.sections[2].summary.focused,true);
    }
});
test('manual collapse survives another background refresh; multiple growers remain independent',()=>{
    const f=fixture([['grower-a',true],['grower-b',true]]);
    api.capture(f.document,f.storage,url);
    api.restore(f.document,f.storage,url);
    f.sections[0].open=false;
    api.capture(f.document,f.storage,url);
    const next=fixture([['grower-b',false],['grower-a',true]]);
    api.restore(next.document,f.storage,url);
    assert.deepEqual(next.sections.map(x=>x.open),[true,false]);
});
test('navigation or filter changes never inherit refresh state; snapshots are consumed once',()=>{
    const f=fixture([['grower-a',true]]),next=fixture([['grower-a',false]]);
    api.capture(f.document,f.storage,url);
    api.restore(next.document,f.storage,url+'&RoomStatus=Empty');
    assert.equal(next.sections[0].open,false);
    api.restore(next.document,f.storage,url);
    assert.equal(next.sections[0].open,false);
});
test('invalid or unavailable storage does not prevent fresh content or refresh',()=>{
    const f=fixture([['grower-a',true]]);
    const broken={getItem(){throw Error('unavailable')},setItem(){throw Error('unavailable')},removeItem(){}};
    assert.doesNotThrow(()=>api.capture(f.document,broken,url));
    assert.doesNotThrow(()=>api.restore(f.document,broken,url));
    f.storage.setItem('cropqc-refresh-expansions','{broken');
    assert.doesNotThrow(()=>api.restore(f.document,f.storage,url));
});
