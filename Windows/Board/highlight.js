'use strict';

// Prism only tokenizes, in this worker. Post back typed text runs, never HTML.
// A highlighter that fails or times out cannot hide the original code.
const aliases = new Map(Object.entries({
  js: 'javascript', mjs: 'javascript', cjs: 'javascript', ts: 'typescript',
  xml: 'markup', html: 'markup', svg: 'markup', py: 'python', python3: 'python',
  sh: 'bash', shell: 'bash', zsh: 'bash', console: 'bash', ps: 'powershell',
  ps1: 'powershell', pwsh: 'powershell', cs: 'csharp', 'c#': 'csharp', 'c++': 'cpp',
  cmd: 'batch', bat: 'batch', golang: 'go', rs: 'rust', kt: 'kotlin', rb: 'ruby',
  yml: 'yaml', md: 'markdown', tex: 'latex', jsonc: 'json', dockerfile: 'docker',
}));

self.onmessage = ({ data }) => {
  const { language, source } = data;
  const name = aliases.get(language) || language;
  const runs = [];
  function flatten(value, type, depth) {
    if (depth > 50 || runs.length > 6000) throw new Error('highlight budget exceeded');
    if (typeof value === 'string') {
      const prev = runs[runs.length - 1];
      if (prev && prev[0] === type) prev[1] += value;
      else runs.push([type, value]);
    } else if (Array.isArray(value)) {
      for (const part of value) flatten(part, type, depth + 1);
    } else {
      flatten(value.content, value.type || type, depth + 1);
    }
  }
  try {
    const grammar = Object.prototype.hasOwnProperty.call(Prism.languages, name) && Prism.languages[name];
    if (!grammar || typeof grammar !== 'object') { self.postMessage(null); return; }
    flatten(Prism.tokenize(source, grammar), '', 0);
    self.postMessage(runs);
  } catch { self.postMessage(null); }
};
