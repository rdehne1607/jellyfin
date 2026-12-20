// Run with jsdom available in NODE_PATH.
const {JSDOM} = require('jsdom');
const fs = require('node:fs');
const assert = require('node:assert/strict');
const read = file => fs.readFileSync(__dirname + '/' + file, 'utf8');
async function check(app) {
  const dom = new JSDOM(read('settings.html'), {runScripts:'outside-only',url:'https://example.org/media-settings'});
  const w = dom.window;
  const el = id => w.document.getElementById(id);
  let submitted;
  w.isSecureContext = true;
  w.fetch = async (path, opts) => {
    assert.equal(path, '/media-settings');
    submitted = JSON.parse(new URLSearchParams(opts.body).get('payload'));
    return {ok:true, json:async()=>({app,config:{CLIENT_SECRET:'saved'},revision:'r',objects:['song.flac'],status:'Idle'})};
  };
  w.eval(read('settings.js'));
  el('key').value='example-key';
  el('unlock').click();
  await new Promise(setImmediate);
  assert.equal(w.document.querySelector('main').hidden,false);
  assert.equal(el('CLIENT_SECRET').value,'');
  assert.equal(Boolean(el('LOGIN_ID')), !['Bazarr','Sonarr','Radarr'].includes(app));
  assert.equal(Boolean(el('JELLY_USERS')), app==='jellyfin');
  assert.equal(Boolean(el('AUTHORIZE_URL')), ['qBittorrent','sabnzbd'].includes(app));
  assert.equal(el('scimPanel').hidden,app!=='jellyfin');
  if(app==='jellyfin'){
    el('SCIM_MODE').value='enabled';
    el('SCIM_PROVISIONING_TOKEN').value='example-test-only-token-for-provisioning';
  }
  el('Mode').value='primary';
  el('Mode').dispatchEvent(new w.Event('change'));
  assert.equal(el('primary').hidden,false);
  el('Bucket').value='media';
  el('CLIENT_ID').value='service';
  el('save').click();
  await new Promise(setImmediate);
  assert.equal(submitted.action,'save');
  assert.equal(submitted.config.Mode,'primary');
  assert.equal(submitted.config.Bucket,'media');
  assert.equal(submitted.config.CLIENT_ID,'service');
  if(app==='jellyfin'){
    assert.equal(submitted.config.SCIM_MODE,'enabled');
    assert.equal(el('SCIM_PROVISIONING_TOKEN').value,'');
  }
  assert.equal(submitted.key,'example-key');
  assert.equal(el('error').textContent,'');
  dom.window.close();
  console.log(app,'settings passed');
}
Promise.all('Radarr Sonarr Lidarr Readarr Ombi jellyfin qBittorrent sabnzbd Bazarr'.split(' ').map(check)).catch(e=>{console.error(e);process.exit(1)});
