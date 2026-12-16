import {readFileSync, type PathOrFileDescriptor} from 'node:fs';
import {fileURLToPath} from 'node:url';

/**
 * Many tests check that the source still has a guard, a label or a wiring by matching its text. The source is
 * formatted by Prettier, which reflows lines and adds spacing whenever code changes. readSource returns TypeScript,
 * TSX, JavaScript and CSS in one compact form those checks can rely on (see compactSource). Other files are returned
 * unchanged, and a call without an encoding returns the raw bytes, like readFileSync.
 */
export function readSource(path: PathOrFileDescriptor): Buffer;
export function readSource(path: PathOrFileDescriptor, encoding: BufferEncoding | {encoding: BufferEncoding}): string;
export function readSource(
  path: PathOrFileDescriptor,
  encoding?: BufferEncoding | {encoding: BufferEncoding}
): string | Buffer {
  if (encoding === undefined) return readFileSync(path);
  const text = readFileSync(path, typeof encoding === 'string' ? encoding : encoding.encoding);
  const name = typeof path === 'string' ? path : path instanceof URL ? fileURLToPath(path) : '';
  if (/\.cs$/i.test(name)) return compactCSharp(text);
  if (/\.css$/i.test(name)) return compactSource(text, 'css');
  if (/\.[cm]?[jt]sx$/i.test(name)) return compactSource(text, 'jsx');
  return /\.[cm]?[jt]s$/i.test(name) ? compactSource(text) : text;
}

/** Characters next to which a line break and its indentation carry no meaning. */
const breakable = new Set('{}()[];,:=<>+-*/%?&|!.~^@'.split(''));
/** Operators Prettier surrounds with single spaces; the compact form has none. */
const operators = new Set('=+-*/%?:&|!,;'.split(''));
/** Keywords Prettier follows with a space before a parenthesis. */
const spacedKeywords =
  /(?:^|[^A-Za-z0-9_$])(?:if|for|while|switch|catch|else|try|finally|do|return|typeof|await|async)$/;
/** After these, a slash starts a regular expression rather than a division or a closing JSX tag. */
const beforeRegex = new Set('(,=:[!&|?{};+-*%>~^'.split(''));
/** A JSX attribute on its own line: `name=` with a value, or a bare boolean attribute. */
const jsxAttribute = /^[A-Za-z_$][\w$-]*(?:=["'{]|[ \t]*\n)/;
/** What can come before a parenthesis Prettier wraps around multi-line JSX. */
const jsxWrapperContext = /(?:&&|\|\||\?\?|[?:=(,]|=>|return)$/;
/** What can come before a `<` that opens a JSX element (rather than a comparison or type arguments). */
const jsxElementContext = /(?:^|[(,=:?&|{}[!]|=>|[^A-Za-z0-9_$]return)$/;
/**
 * The start of a TSX type-parameter list after a `<`: `<T,>`, `<T = …>` or `<T extends …>`, each optionally with a
 * `const` modifier (`<const T,>`). TSX reads only these as generics (plain `<T>` is JSX). A JSX tag name is followed
 * by an attribute, `>` or `/` instead. An attribute named `extends` stays JSX when it has a value
 * (`<Item extends="x" />`) or is the last one (`<Item extends>`); followed by another attribute, it stays JSX unless
 * a `>(` comes later in the window, which every generic arrow has before its parameters.
 */
const typeParameters = /^(?:const\s+)?[A-Za-z_$][\w$]*\s*(?:,|=(?!=)|\s+extends\s+(?![=/>])(?=[^]*?>\s*\())/;
/** Stands for `{" "}`, the explicit space Prettier writes where it wraps JSX text, until the end. */
const jsxSpace = '\u0001';

type Mode = 'code' | 'jsx' | 'css';
type Frame = {kind: 'code'; braces: number} | {kind: 'tag'} | {kind: 'children'};

/**
 * Removes the whitespace and punctuation Prettier adds while keeping string, template, regular-expression and
 * comment text exact:
 * - a line break with its indentation is dropped next to punctuation and otherwise becomes one space, except that
 *   a JSX attribute on its own line keeps one space before it;
 * - a single-line space is dropped next to an operator or comma, before a block's opening brace, after a keyword
 *   before a parenthesis, and after a closing parenthesis (outside CSS);
 * - the parentheses Prettier wraps around multi-line JSX, and a semicolon before a closing brace, are removed;
 * - JSX text keeps its words and spaces, with line breaks read the way JSX reads them.
 * Every other space (JSX text, attributes, `import {x} from`) is kept.
 */
export function compactSource(source: string, mode: Mode = 'code'): string {
  const css = mode === 'css',
    jsx = mode === 'jsx';
  const text = source.replace(/\r\n?/g, '\n').replace(/\{(['"]) \1\}/g, jsx ? jsxSpace : ' ');
  let out = '',
    index = 0,
    pending: '' | ' ' | '\n' = '';
  const parens: boolean[] = [];
  const frames: Frame[] = [{kind: 'code', braces: 0}];
  const top = () => {
    const frame = frames[frames.length - 1];
    if (frame === undefined) throw new Error('compactSource: the frame stack is empty.');
    return frame;
  };
  const previous = () => out[out.length - 1] ?? '';
  const emit = (chunk: string) => {
    if (pending && out.length && !out.endsWith('\n')) {
      const before = previous(),
        // Every chunk is non-empty; '' would match no set or comparison below, exactly like undefined.
        after = chunk[0] ?? '';
      let keep: boolean;
      if (pending === '\n')
        keep =
          (!breakable.has(before) && !breakable.has(after)) ||
          ((before === '}' || before === '"' || /\w/.test(before)) && jsxAttribute.test(text.slice(index)));
      else if (css && after === ':') keep = !breakable.has(before);
      else if (operators.has(before) || operators.has(after)) keep = false;
      else if (before === '<' || before === '>' || after === '>') keep = false;
      else if (after === '<') keep = /(?:^|[^A-Za-z0-9_$])return$/.test(out);
      else if (after === '[') keep = !/(?:^|[^A-Za-z0-9_$])(?:const|let|var)$/.test(out);
      else if (out.endsWith('=>')) keep = false;
      else if (after === '{') keep = /(?:^|[^A-Za-z0-9_$])(?:import|export)$/.test(out);
      else if (after === '(') keep = !spacedKeywords.test(out);
      else if (before === ')') keep = css;
      else if (before === '}') keep = !/^(?:else|catch|finally|while)$/.test(chunk);
      else keep = true;
      if (keep) out += ' ';
    }
    pending = '';
    out += chunk;
  };
  const scan = (start: number, stop: (at: number) => boolean) => {
    let end = start;
    while (end < text.length && !stop(end)) end += text[end] === '\\' ? 2 : 1;
    return end;
  };
  while (index < text.length) {
    const character = text.charAt(index);
    const frame = top();
    if (frame.kind === 'children') {
      if (character === '{') {
        pending = '';
        out += '{';
        frames.push({kind: 'code', braces: 1});
        index++;
        continue;
      }
      if (character === '<') {
        pending = '';
        if (text[index + 1] === '/') {
          const end = text.indexOf('>', index);
          out += text.slice(index, end + 1).replace(/\s+/g, '');
          index = end + 1;
          frames.pop();
        } else {
          out += '<';
          frames.push({kind: 'tag'});
          index++;
        }
        continue;
      }
      let end = index;
      while (end < text.length && text[end] !== '<' && text[end] !== '{') end++;
      const lines = text.slice(index, end).split('\n');
      // A single line passes through unchanged: neither trim applies to it, and an empty one joins to ''.
      out += lines
        .map((line, at) => (at > 0 ? line.trimStart() : line))
        .map((line, at) => (at < lines.length - 1 ? line.trimEnd() : line))
        .filter(line => line.length > 0)
        .join(' ');
      index = end;
      continue;
    }
    if (/\s/.test(character)) {
      pending = character === '\n' || (pending as string) === '\n' ? '\n' : ' ';
      index++;
      continue;
    }
    if (frame.kind === 'tag' && character === '>') {
      pending = '';
      frames.pop();
      if (previous() !== '/') frames.push({kind: 'children'});
      out += '>';
      index++;
      continue;
    }
    if (character === '/' && text[index + 1] === '/' && !css) {
      const end = text.indexOf('\n', index);
      emit(text.slice(index, end < 0 ? text.length : end));
      out += '\n';
      index = end < 0 ? text.length : end + 1;
      continue;
    }
    if (character === '/' && text[index + 1] === '*') {
      const end = text.indexOf('*/', index + 2);
      emit(text.slice(index, end < 0 ? text.length : end + 2));
      index = end < 0 ? text.length : end + 2;
      continue;
    }
    if (character === "'" || character === '"') {
      const end = scan(index + 1, at => text[at] === character || text[at] === '\n');
      emit(text.slice(index, end + 1));
      index = end + 1;
      continue;
    }
    if (character === '`') {
      let depth = 0;
      const end = scan(index + 1, at => {
        if (depth === 0 && text[at] === '`') return true;
        if (text[at] === '$' && text[at + 1] === '{') depth++;
        else if (depth > 0 && text[at] === '{' && text[at - 1] !== '$') depth++;
        else if (depth > 0 && text[at] === '}') depth--;
        return false;
      });
      emit(compactTemplate(text.slice(index, end + 1)));
      index = end + 1;
      continue;
    }
    if (character === '/' && !css) {
      const last = out.slice(-1);
      if (!last || beforeRegex.has(last) || /(?:return|typeof)$/.test(out)) {
        let inClass = false;
        let end = scan(index + 1, at => {
          if (text[at] === '\n') return true;
          if (text[at] === '[') inClass = true;
          else if (text[at] === ']') inClass = false;
          else if (text[at] === '/' && !inClass) return true;
          return false;
        });
        if (text[end] === '/') {
          end++;
          while (end < text.length && /[a-z]/i.test(text.charAt(end))) end++;
          emit(text.slice(index, end));
          index = end;
          continue;
        }
      }
    }
    if (
      jsx &&
      frame.kind === 'code' &&
      character === '<' &&
      /[A-Za-z>]/.test(text[index + 1] ?? '') &&
      !typeParameters.test(text.slice(index + 1, index + 200)) &&
      jsxElementContext.test(out.replace(/ $/, ''))
    ) {
      emit('<');
      frames.push({kind: 'tag'});
      index++;
      continue;
    }
    if (character === '(' && !css) {
      const wrapper = /^\s*</.test(text.slice(index + 1, index + 40)) && jsxWrapperContext.test(out);
      parens.push(wrapper);
      index++;
      if (!wrapper) emit(character);
      else {
        while (/\s/.test(text[index] ?? '')) index++;
        pending = /\w$/.test(out) ? ' ' : '';
      }
      continue;
    }
    if (character === ')' && !css) {
      index++;
      if (parens.pop()) pending = '';
      else emit(character);
      continue;
    }
    if (character === '{' && (frame.kind === 'tag' || frame.kind === 'code')) {
      if (frame.kind === 'tag') frames.push({kind: 'code', braces: 1});
      else frame.braces++;
      emit('{');
      index++;
      continue;
    }
    if (character === '}') {
      if (out.endsWith(';')) out = out.slice(0, -1);
      emit('}');
      index++;
      if (frame.kind === 'code' && --frame.braces === 0 && frames.length > 1) {
        frames.pop();
        pending = '';
      }
      continue;
    }
    if (breakable.has(character)) {
      emit(character);
      index++;
      continue;
    }
    let end = index + 1;
    while (
      end < text.length &&
      !/\s/.test(text.charAt(end)) &&
      !breakable.has(text.charAt(end)) &&
      !`'"\``.includes(text.charAt(end))
    )
      end++;
    emit(text.slice(index, end));
    index = end;
  }
  return jsx ? out.replaceAll(jsxSpace, ' ') : out;
}

/** Compacts the expressions inside a template literal's `${}` and keeps its text exact. */
function compactTemplate(literal: string): string {
  let out = '',
    at = 0;
  while (at < literal.length) {
    if (literal[at] === '\\') {
      out += literal.slice(at, at + 2);
      at += 2;
      continue;
    }
    if (literal[at] === '$' && literal[at + 1] === '{') {
      let depth = 1,
        end = at + 2;
      while (end < literal.length) {
        if (literal[end] === '{') depth++;
        else if (literal[end] === '}' && --depth === 0) break;
        end++;
      }
      out += '${' + compactSource(literal.slice(at + 2, end)) + '}';
      at = end + 1;
      continue;
    }
    out += literal[at++];
  }
  return out;
}

/**
 * C# is formatted by CSharpier, which keeps the usual C# spacing but spreads statements over lines. compactCSharp
 * joins them again: a line break with its indentation becomes one space, or nothing after an opening bracket and
 * before a closing bracket, a dot, a comma or a semicolon. Line comments keep their line break.
 */
export function compactCSharp(source: string): string {
  return source
    .replace(/\r\n?/g, '\n')
    .replace(/(\/\/[^\n]*)\n[ \t]*/g, '$1\u0002')
    .replace(/([([])[ \t]*\n\s*/g, '$1')
    .replace(/[ \t]*\n\s*(?=[)\].,;])/g, '')
    .replace(/,(?=\s*\n\s*[)\]}])/g, '')
    .replace(/;[ \t]*\n\s*(?!\})/g, ';')
    .replace(/[ \t]*\n\s*/g, ' ')
    .replace(/\u0002/g, '\n');
}
