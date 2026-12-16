import test from 'node:test';
import assert from 'node:assert/strict';

import {compactSource} from './support/read-source.ts';

// Synthetic snippets only. Each one ends with a statement Prettier spread over two lines, so a misread that leaves
// the rest of the file as JSX text shows up as kept spaces in `after`.
const after = `const after = (a: number,
  b: number) => a + b;
`;
const compactAfter = 'const after=(a:number,b:number)=>a+b;';

test('a TSX generic arrow is compacted as code, and so is everything after it', () => {
  const snippets: [string, string][] = [
    [
      `const pick = <T extends {id: string}>(items: T[], id: string) => {
  return items.filter(item => item.id === id);
};
`,
      'const pick=<T extends{id:string}>(items:T[],id:string)=>{return items.filter(item=>item.id===id)};'
    ],
    ['const run = useCallback(<T,>(x: T) => x, []);\n', 'const run=useCallback(<T,>(x:T)=>x,[]);'],
    ['const fallback = <T = string>(x: T) => x;\n', 'const fallback=<T=string>(x:T)=>x;'],
    ['const keep = <const T,>(x: T) => x;\n', 'const keep=<const T,>(x:T)=>x;'],
    ['const narrow = <const T extends string>(x: T) => x;\n', 'const narrow=<const T extends string>(x:T)=>x;'],
    [
      'const pair = <K extends string, V,>(key: K, value: V) => ({key, value});\n',
      'const pair=<K extends string,V,>(key:K,value:V)=>({key,value});'
    ]
  ];
  for (const [source, expected] of snippets) {
    const text = source + after;
    assert.equal(compactSource(text, 'jsx'), expected + compactAfter, `jsx mode: ${source.trim()}`);
    assert.equal(compactSource(text, 'jsx'), compactSource(text), `jsx and code mode agree: ${source.trim()}`);
  }
});

test('JSX elements are still read as JSX, keeping their text, and compaction resumes after them', () => {
  const cases: [string, string][] = [
    [
      `function View() {\n  return <p className="a">a + b = {x}</p>;\n}\n`,
      'function View(){return <p className="a">a + b = {x}</p>}'
    ],
    ['const node = cond && <Span a={1}>one + two</Span>;\n', 'const node=cond&&<Span a={1}>one + two</Span>;'],
    // An attribute named `extends` is not a type-parameter list.
    ['const tagged = <Item extends="x">a = b</Item>;\n', 'const tagged=<Item extends="x">a = b</Item>;'],
    ['const flagged = <Item extends>a = b</Item>;\n', 'const flagged=<Item extends>a = b</Item>;'],
    ['const both = <Item extends disabled>a = b</Item>;\n', 'const both=<Item extends disabled>a = b</Item>;'],
    [
      'const spread = <Item\n  extends\n  other="1">a = b</Item>;\n',
      'const spread=<Item extends other="1">a = b</Item>;'
    ],
    // A generic arrow before JSX does not change how the JSX is read.
    [
      'const first = <T extends {id: string}>(items: T[]) => items;\nconst view = <p className="a">a + b = {first([])}</p>;\n',
      'const first=<T extends{id:string}>(items:T[])=>items;const view=<p className="a">a + b = {first([])}</p>;'
    ]
  ];
  for (const [source, expected] of cases) {
    assert.equal(compactSource(source + after, 'jsx'), expected + compactAfter, source.trim());
    assert.notEqual(compactSource(source, 'jsx'), compactSource(source), `JSX text keeps its spaces: ${source.trim()}`);
  }
});

test('a generic function declaration in TSX is unaffected', () => {
  const source = `function choose<T extends string>(value: T, options: readonly T[]) {
  return options.includes(value);
}
`;
  assert.equal(
    compactSource(source + after, 'jsx'),
    'function choose<T extends string>(value:T,options:readonly T[]){return options.includes(value)}' + compactAfter
  );
});
