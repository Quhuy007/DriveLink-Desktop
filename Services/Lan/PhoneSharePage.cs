using System.Net;
namespace DriveLink.Services.Lan;

/// <summary>Trang web cho điện thoại (một tệp HTML, không tải gì từ Internet): gửi tệp lên máy tính và tải tệp được chia sẻ.</summary>
public static class PhoneSharePage
{
    /// <summary>Chỉ cho chạy mã và kiểu viết sẵn trong trang, chỉ gọi về chính máy tính này.</summary>
    public const string Policy = "default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline'; connect-src 'self'; img-src 'self' data:; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";

    public static string Render(string device) => Template.Replace("{{DEVICE}}", WebUtility.HtmlEncode(device.Length > 60 ? device[..60] : device));

    private const string Template = """
<!doctype html>
<html lang="vi">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, viewport-fit=cover">
<meta name="color-scheme" content="dark light">
<meta name="referrer" content="no-referrer">
<title>DriveLink · {{DEVICE}}</title>
<style>
:root{--bg:#0b1020;--card:#151c2f;--line:#273250;--ink:#eef2fa;--muted:#a6b0c4;--accent:#5b8cff;--ok:#4ade80;--bad:#f87171}
@media (prefers-color-scheme:light){:root{--bg:#f3f5fb;--card:#fff;--line:#e1e6f0;--ink:#121926;--muted:#5b6578;--accent:#2f64e6;--ok:#16a34a;--bad:#dc2626}}
*{box-sizing:border-box}
body{margin:0;background:var(--bg);color:var(--ink);font:16px/1.5 system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;padding:16px 16px calc(24px + env(safe-area-inset-bottom))}
main{max-width:640px;margin:0 auto}
header{display:flex;align-items:center;gap:10px;margin:4px 0 16px}
.logo{width:36px;height:36px;border-radius:11px;background:linear-gradient(135deg,#5b8cff,#8b5cf6);display:grid;place-items:center;color:#fff;font-weight:700}
h1{font-size:19px;margin:0}
.sub{color:var(--muted);font-size:13px}
.card{background:var(--card);border:1px solid var(--line);border-radius:20px;padding:16px;margin:12px 0}
h2{font-size:16px;margin:0 0 10px}
.pick{display:block;width:100%;padding:16px;border-radius:14px;border:0;background:var(--accent);color:#fff;font-family:inherit;font-size:17px;font-weight:600}
button.pick:disabled{opacity:.6}
input[type=file]{display:none}
.row{display:flex;align-items:center;gap:10px;padding:10px 0;border-top:1px solid var(--line)}
.row:first-child{border-top:0}
.name{flex:1;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
.size{color:var(--muted);font-size:13px;white-space:nowrap}
a.get{padding:8px 14px;border-radius:12px;background:color-mix(in srgb,var(--accent) 18%,transparent);color:var(--accent);text-decoration:none;font-weight:600;white-space:nowrap}
.bar{height:6px;border-radius:3px;background:var(--line);overflow:hidden;margin-top:6px}
.bar i{display:block;height:100%;width:0;background:var(--accent);transition:width .2s}
.ok{color:var(--ok)}.bad{color:var(--bad)}
.empty{color:var(--muted);font-size:14px;padding:6px 0}
textarea{display:block;width:100%;min-height:84px;padding:12px;border-radius:12px;border:1px solid var(--line);background:var(--bg);color:var(--ink);font:16px/1.45 inherit;font-family:inherit;resize:vertical}
.pick+textarea,textarea+.pick{margin-top:10px}
.note{color:var(--muted);font-size:13px;margin-top:8px;min-height:1.5em}
.shot{display:block;width:100%;max-height:60vh;object-fit:contain;border-radius:12px;background:var(--bg);margin:12px 0 2px}
#clipbox{display:none;margin-bottom:16px}
#off{display:none;background:color-mix(in srgb,var(--bad) 15%,transparent);border-color:var(--bad)}
.foot{color:var(--muted);font-size:12px;text-align:center;margin-top:18px}
</style>
</head>
<body>
<main>
<header><div class="logo">D</div><div><h1>DriveLink</h1><div class="sub">Kết nối với máy tính <b>{{DEVICE}}</b></div></div></header>
<div class="card" id="off"><b>Máy tính đã tắt chia sẻ.</b><div class="sub">Bật lại "Chia sẻ với điện thoại" trên máy tính rồi quét mã QR mới.</div></div>
<section class="card">
<h2>Gửi lên máy tính</h2>
<label class="pick" for="files" role="button">Chọn tệp để gửi</label>
<input id="files" type="file" multiple>
<div id="sent"></div>
</section>
<section class="card">
<h2>Tải từ máy tính</h2>
<div id="list"><div class="empty">Đang tải danh sách…</div></div>
</section>
<section class="card">
<h2>Bảng dán</h2>
<div id="clipbox">
<div class="sub" style="margin-bottom:6px">Máy tính vừa gửi:</div>
<textarea id="cliptext" readonly aria-label="Bảng dán từ máy tính"></textarea>
<button class="pick" id="clipcopy" type="button">Sao chép vào điện thoại</button>
</div>
<textarea id="clipin" placeholder="Dán hoặc gõ văn bản, link ở đây" aria-label="Văn bản gửi sang máy tính"></textarea>
<button class="pick" id="clipsend" type="button">Gửi vào bảng dán máy tính</button>
<div class="note" id="clipnote" role="status">Không gửi mật khẩu hay mã OTP qua đây.</div>
</section>
<p class="foot">Chỉ hoạt động khi điện thoại và máy tính cùng mạng Wi-Fi. Không chia sẻ đường dẫn này cho người khác.</p>
</main>
<script>
const $=s=>document.querySelector(s);
const size=n=>n>=1073741824?(n/1073741824).toFixed(1)+' GB':n>=1048576?(n/1048576).toFixed(1)+' MB':n>=1024?(n/1024).toFixed(0)+' KB':n+' B';
function el(tag,cls,text){const e=document.createElement(tag);if(cls)e.className=cls;if(text!==undefined)e.textContent=text;return e}
function offline(on){$('#off').style.display=on?'block':'none'}
let listKey='';
async function load(){
  try{
    const r=await fetch('api/files',{cache:'no-store'});
    if(!r.ok)throw new Error(r.status);
    const d=await r.json();offline(false);showClip(d.clip);
    // Chỉ dựng lại khi danh sách đổi, để ảnh không phải tải lại mỗi 5 giây.
    const key=JSON.stringify(d.files);if(key===listKey)return;listKey=key;
    const list=$('#list');list.replaceChildren();
    if(!d.files.length){list.append(el('div','empty','Máy tính chưa chia sẻ tệp nào.'));return}
    for(const f of d.files){
      if(f.image){const i=el('img','shot');i.src='f/'+encodeURIComponent(f.id)+'?view=1';i.alt=f.name;i.title='Nhấn giữ để lưu ảnh';i.onerror=()=>i.remove();list.append(i)}
      const row=el('div','row');if(f.image)row.style.borderTop='0';row.append(el('div','name',f.name),el('div','size',size(f.size)));
      const a=el('a','get','Tải về');a.href='f/'+encodeURIComponent(f.id);a.setAttribute('download',f.name);row.append(a);list.append(row);
    }
  }catch(e){offline(true)}
}
function send(file){
  return new Promise(done=>{
    const box=el('div','row');const info=el('div','name',file.name);const state=el('div','size','0%');
    const wrap=el('div');wrap.style.flex='1';wrap.style.minWidth='0';const bar=el('div','bar');const fill=el('i');bar.append(fill);wrap.append(info,bar);
    box.append(wrap,state);$('#sent').prepend(box);
    const x=new XMLHttpRequest();
    x.open('PUT','upload?name='+encodeURIComponent(file.name));
    x.upload.onprogress=e=>{if(e.lengthComputable){const p=Math.round(e.loaded*100/e.total);fill.style.width=p+'%';state.textContent=p+'%'}};
    x.onload=()=>{if(x.status===200){fill.style.width='100%';state.textContent='Đã gửi';state.className='size ok'}else{state.textContent=x.status===507?'Máy tính hết chỗ':'Lỗi '+x.status;state.className='size bad';if(x.status===404)offline(true)}done()};
    x.onerror=()=>{state.textContent='Mất kết nối';state.className='size bad';done()};
    x.send(file);
  });
}
$('#files').addEventListener('change',async e=>{const files=[...e.target.files];e.target.value='';for(const f of files)await send(f)});
let clipId='';
function note(text,cls){const n=$('#clipnote');n.textContent=text;n.className='note '+(cls||'')}
async function showClip(id){
  if(id===clipId)return;
  if(!id){clipId='';$('#clipbox').style.display='none';$('#cliptext').value='';return}
  try{const r=await fetch('api/clip',{cache:'no-store'});if(!r.ok)return;const d=await r.json();clipId=d.id;$('#cliptext').value=d.text;$('#clipbox').style.display='block'}catch(e){}
}
$('#clipcopy').addEventListener('click',()=>{
  const t=$('#cliptext');t.focus();t.select();t.setSelectionRange(0,t.value.length);
  let ok=false;try{ok=document.execCommand('copy')}catch(e){}
  note(ok?'Đã sao chép vào điện thoại.':'Nhấn giữ vào ô chữ rồi chọn Sao chép.',ok?'ok':'bad');
});
$('#clipsend').addEventListener('click',async()=>{
  const box=$('#clipin');if(!box.value){note('Hãy dán văn bản vào ô trước.','bad');box.focus();return}
  if(new Blob([box.value]).size>262144){note('Văn bản quá dài (tối đa 256 KB). Hãy gửi dạng tệp.','bad');return}
  const b=$('#clipsend');b.disabled=true;
  try{
    const r=await fetch('api/clip',{method:'PUT',body:box.value});
    if(r.ok){box.value='';note('Đã gửi. Trên máy tính bấm Ctrl+V để dán.','ok')}
    else note(r.status===413?'Văn bản quá dài (tối đa 256 KB). Hãy gửi dạng tệp.':'Chưa gửi được (lỗi '+r.status+').','bad');
  }catch(e){note('Mất kết nối với máy tính.','bad')}
  b.disabled=false;
});
load();setInterval(load,5000);
</script>
</body>
</html>
""";
}
