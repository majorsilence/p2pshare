import { dotnet } from './_framework/dotnet.js';

// Shows why the window can't start, in place of it.
function problem(message) {
  const out = document.getElementById('out');
  out.textContent = '';
  const note = document.createElement('p');
  note.className = 'app-note';
  note.textContent = message;
  out.appendChild(note);
}

try {
  const runtime = await dotnet.withDiagnosticTracing(false).create();

  // What the window asks of the page (see Program.cs).
  runtime.setModuleImports('page', {
    load: key => { try { return localStorage.getItem(key) ?? ''; } catch { return ''; } },
    store: (key, value) => { try { localStorage.setItem(key, value); } catch { /* private mode: not kept */ } },
    navigate: path => location.replace(path),
    problem
  });

  await runtime.runMain(runtime.getConfig().mainAssemblyName, [location.href]);
} catch (error) {
  console.error(error);
  problem('P2PShare could not start in this browser. Reload the page, or sign in again at /login.');
}
