import english from './locales/en.json';

const modules = import.meta.glob('./locales/*.json', { eager: true, import: 'default' });
export const LANGUAGES = { en: 'English', nl: 'Nederlands', de: 'Deutsch', fr: 'Français', es: 'Español', it: 'Italiano', pl: 'Polski', ko: '한국어', ru: 'Русский', pt: 'Português (Brasil)' };
const dictionaries = Object.fromEntries(Object.entries(modules).map(([file, values]) => [file.match(/\/([a-z]{2})\.json$/)[1], values]));
let language;
try { language = localStorage.getItem('pitcrew_lang'); } catch { /* private browsing */ }
language ||= (navigator.language || 'en').slice(0, 2).toLowerCase();
if (!LANGUAGES[language]) language = 'en';
const keysByEnglish = new Map(Object.entries(english).map(([key, text]) => [text, key]));

/** Values are inserted into text nodes by callers, never interpreted as HTML. */
export function pt(key, values = {}) {
  const template = dictionaries[language]?.[key] ?? english[key] ?? key;
  return template.replace(/\{(\w+)\}/g, (match, name) => Object.hasOwn(values, name) ? String(values[name]) : match);
}

/** Known interface labels held in arrays/data objects, rather than written directly into a UI sink. */
export function label(text) {
  const key = keysByEnglish.get(text);
  return key ? pt(key) : text;
}

/** Localize the original, static UI before any user data is rendered. No observer rewrites livery names or user text. */
export function localizeMarkup(root = document.body) {
  if (!root) return;
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  const nodes = [];
  while (walker.nextNode()) nodes.push(walker.currentNode);
  for (const node of nodes) {
    if (node.parentElement?.closest('script,style,textarea')) continue;
    const text = node.textContent.trim();
    const key = keysByEnglish.get(text);
    if (key) node.textContent = node.textContent.replace(text, pt(key));
  }
  for (const element of root.querySelectorAll('[title],[placeholder],[aria-label]')) {
    for (const attribute of ['title', 'placeholder', 'aria-label']) {
      const text = element.getAttribute(attribute);
      const key = text && keysByEnglish.get(text);
      if (key) element.setAttribute(attribute, pt(key));
    }
  }
  for (const input of root.querySelectorAll('input[type="text"][value]')) {
    const key = keysByEnglish.get(input.defaultValue);
    if (key && input.value === input.defaultValue) input.value = pt(key);
  }
  document.documentElement.lang = language;
}

export function installLanguageSelector(beforeReload) {
  localizeMarkup();
  const select = document.createElement('select');
  select.id = 'paintboothLanguage';
  select.setAttribute('aria-label', label('Language'));
  for (const [code, name] of Object.entries(LANGUAGES)) {
    const option = document.createElement('option'); option.value = code; option.textContent = name;
    select.appendChild(option);
  }
  select.value = language;
  select.addEventListener('change', async () => {
    select.disabled = true;
    try {
      // PaintBooth's autosave is debounced. Flush it before reloading so changing language cannot lose paint.
      if (beforeReload) await beforeReload();
      localStorage.setItem('pitcrew_lang', select.value);
      location.reload();
    } catch (error) {
      select.value = language;
      select.disabled = false;
      console.warn('Language change could not be saved', error);
    }
  });
  document.getElementById('sideHead').appendChild(select);
}
