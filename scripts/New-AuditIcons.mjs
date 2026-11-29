// Renders the A.U.D.I.T. mark (portable-launcher/AUDIT-logo.svg) into the page logo, the browser favicon, and the
// Windows application icon, so the tailorable edition is easy to tell apart from R.A.P.T.O.R. in the taskbar.
// Run: node scripts/New-AuditIcons.mjs   (uses the Playwright Chromium the end-to-end tests already install)
import {readFileSync,writeFileSync} from 'node:fs';
import {chromium} from '@playwright/test';

const root=new URL('../',import.meta.url),svg=readFileSync(new URL('portable-launcher/AUDIT-logo.svg',root),'utf8');
const browser=await chromium.launch();
try{
 const page=await browser.newPage({deviceScaleFactor:1});
 const render=async size=>{
  await page.setViewportSize({width:size,height:size});
  await page.setContent(`<!doctype html><html><body style="margin:0;background:transparent">${svg.replace('width="512" height="512"',`width="${size}" height="${size}"`)}</body></html>`);
  return page.locator('svg').screenshot({omitBackground:true});
 };
 // An .ico file of PNG images: a 6-byte header, a 16-byte entry per image, then the images.
 const ico=images=>{
  const header=Buffer.alloc(6+16*images.length);header.writeUInt16LE(0,0);header.writeUInt16LE(1,2);header.writeUInt16LE(images.length,4);
  let offset=header.length;
  images.forEach(({size,png},index)=>{const at=6+16*index;header.writeUInt8(size>=256?0:size,at);header.writeUInt8(size>=256?0:size,at+1);header.writeUInt8(0,at+2);header.writeUInt8(0,at+3);header.writeUInt16LE(1,at+4);header.writeUInt16LE(32,at+6);header.writeUInt32LE(png.length,at+8);header.writeUInt32LE(offset,at+12);offset+=png.length});
  return Buffer.concat([header,...images.map(image=>image.png)]);
 };
 const sized=async sizes=>{const images=[];for(const size of sizes)images.push({size,png:await render(size)});return images};
 writeFileSync(new URL('public/raptor-icon.png',root),await render(512));
 writeFileSync(new URL('public/favicon.ico',root),ico(await sized([16,32,48])));
 writeFileSync(new URL('portable-launcher/RAPTOR.ico',root),ico(await sized([16,24,32,48,64,128,256])));
}finally{await browser.close()}
console.log('Wrote public/raptor-icon.png, public/favicon.ico and portable-launcher/RAPTOR.ico');
