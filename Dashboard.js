"use strict";

const form = document.querySelector("#settings");
const connection = document.querySelector("#connection");
const save = document.querySelector("#save");
const exit = document.querySelector("#exit");
const feedback = document.querySelector("#feedback");
const preview = document.querySelector(".activity");
const badge = document.querySelector("#badge");
const options = ["Project", "File", "Model", "Agents", "Limits", "Timer", "Badge", "AutoUpdate"];
const example = { project: "CodexRPC", work: "Изменяет file.c", model: "gpt-6.2 / high", agents: 2, limits: "5ч 89% · 7д 95%" };
const fields = form.elements;
let state;
let dirty = false;
let writing = false;
let exited = false;
let revision = 0;
let key = location.hash.slice(1);
if (key) {
  sessionStorage.setItem("codex-panel", key);
  history.replaceState(null, "", location.pathname);
} else {
  key = sessionStorage.getItem("codex-panel");
}

function readForm() {
  return {
    Startup: fields.startup.checked,
    Paused: fields.paused.checked,
    Options: {
      ...Object.fromEntries(options.map(name => [name, fields[name.toLowerCase()].checked])),
      Idle: !fields.hideIdle.checked,
      Rotation: Number(fields.rotation.value)
    }
  };
}

function writeForm(data) {
  for (const name of options) fields[name.toLowerCase()].checked = data.options[name];
  fields.hideIdle.checked = !data.options.Idle;
  fields.rotation.value = data.options.Rotation;
  fields.startup.checked = data.startup;
  fields.paused.checked = data.paused;
}

function elapsed(started) {
  if (!started) return "0:42";
  const seconds = Math.max(0, Math.floor(Date.now() / 1000 - started));
  const minutes = Math.floor(seconds / 60);
  return minutes + ":" + String(seconds % 60).padStart(2, "0");
}

function render() {
  if (!state) return;
  const { Options: config, Paused: paused } = readForm();
  const live = state.live;
  const data = live ?? example;
  const showCard = !paused && Boolean(live || config.Idle);
  const details = config.File ? data.work : "Работает над задачей";
  const position = live && state.projects.length > 1 ? ` [${state.current + 1}/${state.projects.length}]` : "";
  const model = config.Model ? "Модель: " + (data.model || "нет данных") : "";
  const agents = config.Agents ? "Субагенты: " + data.agents : "";
  const badgeText = [model, agents].filter(Boolean).join(" · ");
  const limits = config.Limits && data.limits ? "Осталось: " + data.limits : "";
  badge.hidden = !(config.Badge && badgeText);
  document.querySelector("#preview-kind").textContent = live ? "Текущая задача" : "Пример";
  document.querySelector("#details").textContent = config.Project
    ? `${data.project}${position} · ${details}` : details;
  document.querySelector("#metadata").textContent = [config.Badge ? "" : badgeText, limits].filter(Boolean).join(" · ");
  document.querySelector("#badge-info").textContent = badgeText;
  document.querySelector("#clock").textContent = config.Timer ? elapsed(data.started) : "";
  preview.hidden = !showCard;
  document.querySelector("#empty").hidden = showCard;

  const projects = state.projects.map((name, index) => {
    const row = document.createElement("li");
    row.className = index === state.current ? "active" : "project";
    row.textContent = name;
    return row;
  });
  if (!projects.length) {
    const row = document.createElement("li");
    row.textContent = "Нет активных проектов";
    projects.push(row);
  }
  document.querySelector("#projects").replaceChildren(...projects);
}

async function api(path, body) {
  const headers = { "X-Codex-Panel": key ?? "" };
  const request = { headers, cache: "no-store" };
  if (body) {
    headers["Content-Type"] = "application/json";
    request.method = "POST";
    request.body = JSON.stringify(body);
  }
  const response = await fetch(path, request);
  if (!response.ok) throw new Error(String(response.status));
  return response.json();
}

function online(data) {
  state = data;
  if (!dirty) writeForm(state);
  connection.textContent = state.status;
  connection.dataset.online = "true";
  document.querySelector("#startup-status").textContent = data.startupStatus;
  save.disabled = !dirty || writing;
  exit.disabled = writing;
  render();
}

async function poll() {
  if (exited) return;
  if (!writing) {
    const requested = revision;
    try {
      const data = await api("/api/state");
      if (!writing && !exited && requested === revision) online(data);
    } catch {
      if (writing || exited || requested !== revision) {
        setTimeout(poll, 1500);
        return;
      }
      connection.textContent = "Нет связи с Codex RPC";
      connection.dataset.online = "false";
      save.disabled = exit.disabled = true;
      if (!state) feedback.textContent = "Открой настройки кликом по значку в трее.";
    }
  }
  setTimeout(poll, 1500);
}

form.addEventListener("input", () => {
  if (!state || writing) return;
  dirty = true;
  save.disabled = connection.dataset.online !== "true";
  feedback.textContent = "";
  render();
});

form.addEventListener("submit", async event => {
  event.preventDefault();
  if (!state || writing) return;
  writing = true;
  revision++;
  save.disabled = exit.disabled = true;
  try {
    const data = await api("/api/settings", readForm());
    dirty = false;
    online(data);
    feedback.textContent = "Настройки сохранены.";
  } catch {
    feedback.textContent = "Не удалось сохранить настройки. Проверь, запущен ли RPC.";
  } finally {
    writing = false;
    save.disabled = !dirty;
    exit.disabled = false;
  }
});

exit.addEventListener("click", async () => {
  if (writing || !window.confirm("Выйти из Codex RPC и скрыть карточку Discord?")) return;
  writing = true;
  revision++;
  try {
    await api("/api/exit", {});
    exited = true;
    connection.textContent = "Codex RPC закрыт";
    connection.dataset.online = "false";
    save.disabled = exit.disabled = true;
    feedback.textContent = "Запусти CodexRPC.exe, чтобы снова открыть настройки.";
  } catch {
    feedback.textContent = "Не удалось закрыть Codex RPC.";
  } finally {
    writing = false;
  }
});

poll();
