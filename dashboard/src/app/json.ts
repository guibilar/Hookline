/**
 * Adds line breaks and spaces to valid JSON text. JSON.parse is not used, because it changes the data: it rounds large
 * numbers, sorts keys that are numbers, and drops repeated keys.
 */
export function formatJson(text: string): string {
  let out = '';
  let depth = 0;
  const line = () => '\n' + '  '.repeat(depth);
  for (let i = 0; i < text.length; i++) {
    const c = text[i];
    if (c === '"') {
      const start = i++;
      while (text[i] !== '"') i += text[i] === '\\' ? 2 : 1;
      out += text.slice(start, i + 1);
    } else if (c === '{' || c === '[') {
      const rest = /[^\s]/g;
      rest.lastIndex = i + 1;
      const next = rest.exec(text)!;
      if (next[0] === '}' || next[0] === ']') {
        out += c + next[0];
        i = next.index;
      } else {
        depth++;
        out += c + line();
      }
    } else if (c === '}' || c === ']') {
      depth--;
      out += line() + c;
    } else if (c === ',') out += c + line();
    else if (c === ':') out += ': ';
    else if (c.trim()) out += c;
  }
  return out;
}
