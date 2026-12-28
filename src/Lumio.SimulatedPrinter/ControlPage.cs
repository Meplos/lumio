namespace Lumio.SimulatedPrinter;

internal static class ControlPage
{
    public const string Html = """
<!doctype html>
<html lang="en">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1">
<title>Canon SELPHY CP1500 – Simulated printer</title>
<style>
  :root { color-scheme: dark; --bg:#050506; --surface:#0e0e10; --elev:#17171a; --border:#2f2b24; --gold:#c9a75a; --gold-light:#e7cd8a; --danger:#cd625c; --text:#f6f2e8; --muted:#b8b1a2; }
  * { box-sizing: border-box; }
  body { margin:0; background:var(--bg); color:var(--text); font-family: system-ui, -apple-system, "Segoe UI", Roboto, sans-serif; }
  main { max-width: 760px; margin: 0 auto; padding: 28px 18px 48px; display: grid; gap: 16px; }
  header { display:flex; justify-content:space-between; align-items:flex-start; gap:12px; }
  h1 { margin:0; font-size: 24px; }
  h1 small { color: var(--gold-light); font-size: 11px; letter-spacing: .12em; margin-left: 8px; }
  h2 { margin: 0 0 10px; font-size: 12px; letter-spacing: .1em; text-transform: uppercase; color: var(--gold-light); }
  p { margin: 0; color: var(--muted); }
  .card { background: var(--elev); border: 1px solid var(--border); border-radius: 16px; padding: 18px; }
  .grid { display:grid; grid-template-columns: 1fr 1fr; gap: 16px; }
  .status { font-size: 22px; font-weight: 600; color: var(--gold-light); margin-top: 8px; }
  .bar { height: 10px; background: var(--surface); border-radius: 999px; overflow: hidden; margin-bottom: 8px; }
  .bar > span { display:block; height:100%; width:0; background: linear-gradient(90deg,#8c6a2e,#c9a75a,#f3e3ae); transition: width .25s ease; }
  .buttons { display:flex; flex-wrap: wrap; gap: 8px; margin-bottom: 10px; }
  button { appearance:none; border: 1px solid var(--border); background: var(--surface); color: var(--text); padding: 10px 14px; border-radius: 10px; font-weight: 600; cursor: pointer; }
  button:hover { border-color: var(--gold); color: var(--gold-light); }
  button.active { border-color: var(--gold); background: var(--gold); color: #0b0a08; }
  button.danger { border-color: #7c3c38; }
  button.danger:hover { border-color: var(--danger); color: #ffb4af; }
  .path { font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: 12px; word-break: break-all; margin-top: 8px; }
  #preview { display:block; max-width: 100%; max-height: 380px; border-radius: 12px; margin-top: 4px; }
  #preview:not([src]) { display:none; }
  @media (max-width: 560px) { .grid { grid-template-columns: 1fr; } }
</style>
</head>
<body>
<main>
  <header>
    <div>
      <h1>Canon SELPHY CP1500<small>SIMULATION</small></h1>
      <p>IPP endpoint: <code id="ippPath">/ipp/print</code></p>
    </div>
  </header>

  <section class="card">
    <h2>Printer status</h2>
    <div class="status" id="status">Loading…</div>
    <p id="message"></p>
  </section>

  <section class="grid">
    <div class="card">
      <h2>Paper</h2>
      <div class="bar"><span id="paperBar"></span></div>
      <p id="paperText"></p>
    </div>
    <div class="card">
      <h2>Ink</h2>
      <div class="bar"><span id="inkBar"></span></div>
      <p id="inkText"></p>
    </div>
  </section>

  <section class="card">
    <h2>Simulated fault</h2>
    <div class="buttons" id="faultButtons">
      <button data-fault="None">None (ready)</button>
      <button data-fault="Offline">Offline</button>
      <button data-fault="PaperJam">Paper jam</button>
      <button data-fault="CoverOpen">Cover open</button>
    </div>
  </section>

  <section class="card">
    <h2>Actions</h2>
    <div class="buttons">
      <button id="refillPaper">Reload paper (108)</button>
      <button id="refillInk">Replace ink (108)</button>
      <button id="reset" class="danger">Reset printer</button>
    </div>
    <p id="total"></p>
    <p class="path" id="printsDirectory"></p>
  </section>

  <section class="card">
    <h2>Latest simulated print</h2>
    <img id="preview" alt="Latest simulated print">
    <p id="noPreview">No print saved yet.</p>
  </section>
</main>
<script>
  const $ = id => document.getElementById(id);
  let lastTotal = -1;

  async function post(url, body) {
    const response = await fetch(url, {
      method: 'POST',
      headers: body === undefined ? {} : { 'Content-Type': 'text/plain' },
      body,
    });
    if (!response.ok) {
      const text = await response.text();
      alert(text || ('HTTP ' + response.status));
    }
    await refresh();
  }

  document.querySelectorAll('[data-fault]').forEach(button =>
    button.addEventListener('click', () => post('/api/fault', button.dataset.fault)));
  $('refillPaper').addEventListener('click', () => post('/api/refill-paper'));
  $('refillInk').addEventListener('click', () => post('/api/refill-ink'));
  $('reset').addEventListener('click', () => post('/api/reset'));

  function statusLabel(s) {
    if (s.fault === 'Offline') return 'Offline';
    if (s.fault === 'PaperJam') return 'Paper jam';
    if (s.fault === 'CoverOpen') return 'Cover open';
    if (s.paperRemaining <= 0) return 'Out of paper';
    if (s.inkRemaining <= 0) return 'Out of ink';
    if (s.isPrinting) return 'Printing – ' + s.printingCopies + ' sheet(s)…';
    return 'Ready';
  }

  async function refresh() {
    try {
      const response = await fetch('/api/status', { cache: 'no-store' });
      const s = await response.json();
      $('status').textContent = statusLabel(s);
      $('message').textContent = s.message || '';
      $('paperBar').style.width = Math.round(100 * s.paperRemaining / s.paperCapacity) + '%';
      $('inkBar').style.width = Math.round(100 * s.inkRemaining / s.inkCapacity) + '%';
      $('paperText').textContent = s.paperRemaining + ' / ' + s.paperCapacity + ' sheets';
      $('inkText').textContent = s.inkRemaining + ' / ' + s.inkCapacity + ' prints';
      $('total').textContent = 'Simulated prints in total: ' + s.totalPrinted;
      $('printsDirectory').textContent = 'Prints folder: ' + s.printsDirectory;
      $('ippPath').textContent = s.ippPath;
      document.querySelectorAll('[data-fault]').forEach(button =>
        button.classList.toggle('active', button.dataset.fault === s.fault));

      if (s.totalPrinted !== lastTotal) {
        lastTotal = s.totalPrinted;
        if (s.totalPrinted > 0) {
          $('preview').src = '/prints/latest?t=' + Date.now();
          $('noPreview').style.display = 'none';
        } else {
          $('preview').removeAttribute('src');
          $('noPreview').style.display = '';
        }
      }
    } catch (error) {
      $('status').textContent = 'Printer unreachable';
      $('message').textContent = String(error);
    }
  }

  refresh();
  setInterval(refresh, 1000);
</script>
</body>
</html>
""";
}
