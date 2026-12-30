'use strict';

const defaults = {theme: 'default', fontSize: 15, cursorStyle: 'bar', cursorBlink: true};
let preferences = defaults, previewTheme = '', savingSettings = false;

// Terminal colors are local constants. Only the preset ID goes into config.json.
function palette(name, background, foreground, accent, selection, normal, bright) {
  const theme = {background, foreground, cursor: accent, cursorAccent: background, selectionBackground: selection};
  const colors = ['black', 'red', 'green', 'yellow', 'blue', 'magenta', 'cyan', 'white'];
  const dim = normal.split(' '), bold = bright.split(' ');
  colors.forEach((color, i) => {
    theme[color] = '#' + dim[i];
    theme['bright' + color[0].toUpperCase() + color.slice(1)] = '#' + bold[i];
  });
  return {name, theme};
}

const palettes = {
  default: palette('', '#0f1923', '#deebf2', '#93f6d8', '#315267',
    '283745 ff9287 72dfb9 e6c779 70aff6 ce9de7 69d7da deebf2',
    '8194a5 ffa69f 94f5cc f9e595 9bcaff e6befb 98ecf2 ffffff'),
  'dark-plus': palette('Dark+', '#1e1e1e', '#d4d4d4', '#75beff', '#264f78',
    '000000 cd3131 0dbc79 e5e510 2472c8 bc3fbc 11a8cd e5e5e5',
    '666666 f14c4c 23d18b f5f543 3b8eea d670d6 29b8db ffffff'),
  'light-plus': palette('Light+', '#ffffff', '#242424', '#005fb8', '#add6ff',
    '000000 b52020 107c10 795e00 0451a5 9a189a 006f83 767676',
    '555555 cd3131 16825d 966500 006abd af23af 007e92 a5a5a5'),
  'one-dark': palette('One Dark', '#282c34', '#abb2bf', '#61afef', '#3e4451',
    '1d2026 e06c75 98c379 e5c07b 61afef c678dd 56b6c2 abb2bf',
    '737984 ef8089 b3df95 f3d294 84c7ff db94ee 7dd4df e6eaf1'),
  dracula: palette('Dracula', '#282a36', '#f8f8f2', '#bd93f9', '#44475a',
    '21222c ff5555 50fa7b f1fa8c bd93f9 ff79c6 8be9fd f8f8f2',
    '6272a4 ff6e6e 69ff94 ffffaa d6acff ff92df a4ffff ffffff'),
  'solarized-dark': palette('Solarized Dark', '#002b36', '#93a1a1', '#2aa198', '#164958',
    '073642 dc322f 859900 b58900 268bd2 d33682 2aa198 eee8d5',
    '657b83 cb4b16 a0b52d d8a800 57a8e2 987ada 47beb0 fdf6e3')
};

function terminalOptions() {
  return {...preferences, theme: palettes[previewTheme || preferences.theme].theme};
}

function applyTheme(id) {
  if (previewTheme === id) return;
  previewTheme = id;
  const root = document.documentElement;
  const {theme} = palettes[id];
  root.dataset.theme = id;
  root.style.setProperty('--terminal-bg', theme.background);
  root.style.setProperty('--terminal-fg', theme.foreground);
  root.style.setProperty('--accent', theme.cursor);
  for (const tab of tabs.values()) tab.term.options.theme = theme;
}

function loadSettings(settings) {
  const previous = preferences;
  preferences = settings || defaults;
  applyTheme(preferences.theme);
  for (const key of ['fontSize', 'cursorBlink', 'cursorStyle']) {
    if (previous[key] === preferences[key]) continue;
    for (const tab of tabs.values()) tab.term.options[key] = preferences[key];
  }
  if (previous.fontSize !== preferences.fontSize) scheduleLayout();
}

function updateSample() {
  const sample = $('#sample');
  const {theme} = palettes[previewTheme];
  sample.style.setProperty('--prompt', theme.green);
  sample.style.setProperty('--path', theme.brightBlue);
  if ($('#fontSize').validity.valid) sample.style.fontSize = $('#fontSize').value + 'px';
  sample.dataset.cursor = $('#cursorStyle').value;
  sample.classList.toggle('blink', $('#cursorBlink').checked);
}

function populateSettings(values) {
  $('#fontSize').value = values.fontSize;
  $('#cursorStyle').value = values.cursorStyle;
  $('#cursorBlink').checked = values.cursorBlink;
  $('#themes input[value="' + values.theme + '"]').checked = true;
  applyTheme(values.theme);
  updateSample();
}

function openSettings() {
  if ($('#settings').open || savingSettings) return;
  closePicker();
  finishTabDrag();
  $('#settingsError').hidden = true;
  $('#interfaceLanguage').value = document.documentElement.lang;
  text('#themes .defaultName', label('defaultTheme'));
  populateSettings(preferences);
  $('#settings').showModal();
  $('#themes input:checked').focus({preventScroll: true});
}

function closeSettings() {
  if (!$('#settings').open) return;
  applyTheme(preferences.theme);
  $('#settings').close();
  tabs.get(active)?.term.focus();
}

function requestSettings(values, language) {
  if (savingSettings) return;
  savingSettings = true;
  $('#saveSettings').disabled = $('#quickLanguage').disabled = true;
  $('#settingsError').hidden = true;
  post('saveSettings', {...values, language});
}

function settingsResult(m) {
  savingSettings = false;
  $('#saveSettings').disabled = $('#quickLanguage').disabled = false;
  if (m.type === 'settingsFailed') {
    if ($('#settings').open) $('#settingsError').hidden = false;
    else notice('settingsError');
    return;
  }
  loadSettings(m.settings);
  closeSettings();
  setLanguage(m);
  render();
}

function initSettings() {
  for (const [id, {name, theme}] of Object.entries(palettes)) {
    const option = document.createElement('label');
    const radio = document.createElement('input');
    radio.type = 'radio';
    radio.name = 'theme';
    radio.value = id;
    const colors = span('', 'swatch');
    colors.style.background = theme.background;
    for (const color of [theme.green, theme.blue, theme.magenta, theme.yellow, theme.red]) {
      const chip = span('');
      chip.style.background = color;
      colors.append(chip);
    }
    option.append(radio, span(name, name ? '' : 'defaultName'), colors);
    $('#themes').append(option);
  }
  $('#settingsButton').onclick = openSettings;
  $('#themes').onchange = e => { applyTheme(e.target.value); updateSample(); };
  $('#fontSize').oninput = $('#cursorStyle').onchange = $('#cursorBlink').onchange = updateSample;
  $('#defaults').onclick = () => populateSettings(defaults);
  $('#dismissSettings').onclick = $('#cancelSettings').onclick = closeSettings;
  $('#settings').oncancel = e => { e.preventDefault(); closeSettings(); };
  $('#saveSettings').onclick = () => {
    if (!$('#fontSize').reportValidity()) return;
    requestSettings({theme: previewTheme, fontSize: $('#fontSize').valueAsNumber,
      cursorStyle: $('#cursorStyle').value, cursorBlink: $('#cursorBlink').checked}, $('#interfaceLanguage').value);
  };
  $('#quickLanguage').onclick = () => requestSettings(preferences, document.documentElement.lang === 'zh' ? 'en' : 'zh');
}
