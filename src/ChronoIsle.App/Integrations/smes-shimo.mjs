// Run through the installed Ego Lite CLI. This module uses only the signed-in Shimo page.
const fs = await import("node:fs/promises");
const path = await import("node:path");
const { randomUUID } = await import("node:crypto");
const { directory, allowWrite, runId } = globalThis.chronoSmesSync;
const settings = JSON.parse(await fs.readFile(path.join(directory, "connection.json"), "utf8"));
const assignee = settings.assignee?.trim();
const url = new URL(settings.url);
if (url.origin !== "https://shimo.im" || !/^\/tables\/[\w-]+$/.test(url.pathname) ||
    !url.searchParams.get("table") || !url.searchParams.get("view") || !assignee) {
  throw new Error("石墨同步需要指定应用表格和任务执行人。");
}
const started = new Date().toISOString();
const outboxPath = path.join(directory, "outbox.json");
const readOutbox = async () => {
  const contents = await fs.readFile(outboxPath, "utf8").catch(error => {
    if (error.code !== "ENOENT") throw error;
    return '{"reports":[],"updates":[]}';
  });
  const result = JSON.parse(contents);
  if (result.assignee && result.assignee !== assignee) throw new Error("石墨执行人配置已变化。");
  return result;
};
const outbox = await readOutbox();
const pending = new Map(outbox.reports.map(report => [report.recordId, report]));
const updatesByRecord = Map.groupBy(outbox.updates ?? [], update => update.recordId);
const task = await taskSpace(`ChronoIsle sMES 同步 ${randomUUID()}`);
const page = task.page("p1");
const failures = new Map();
const reportAreas = ["88", "测试区"];
const updateAreas = [...reportAreas, "预发区", "正式区"];
const versionAliases = { "70": "7.0", "71": "7.1" };
const active = progress => progress === "待开始" || progress === "进行中";
const plain = value => (value ?? "").replace(/\r\n?/g, "\n").trim();

try {
  await page.goto(url.href);
  let view = await readCurrentView(page, allowWrite);
  const versionChanges = view.versionChanges;
  const blockedVersions = view.blockedVersions;
  const attempted = new Map();
  if (allowWrite && (pending.size || updatesByRecord.size)) {
    const available = new Set(view.records.map(record => record.id));
    for (const id of new Set([...pending.keys(), ...updatesByRecord.keys()])) {
      if (!available.has(id)) failures.set(id, "当前视图找不到待更新记录");
    }
    for (const cell of view.records) {
      const report = pending.get(cell.id);
      const requestedUpdates = updatesByRecord.get(cell.id) ?? [];
      if (!report && !requestedUpdates.length) continue;
      const current = await readOutbox();
      const queuedReport = report && current.reports.some(entry => entry.operationId === report.operationId) ? report : null;
      const areas = requestedUpdates.filter(update => (current.updates ?? []).some(entry => entry.operationId === update.operationId))
        .map(update => update.area);
      if (!queuedReport && !areas.length) continue;
      if (writeConfirmed(cell, queuedReport, areas)) continue;
      attempted.set(cell.id, { report: queuedReport, areas });
      let stage = "定位记录";
      try {
        if (queuedReport) {
          const result = await readView(page, false, [], { report: queuedReport, areas });
          if (result.reportError) { failures.set(cell.id, result.reportError); continue; }
          if (result.reportSubmitted) continue;
        }
        await positionRecord(cell);
        stage = "打开并核对记录详情";
        await openRecord(cell.id);
        try {
          if (queuedReport) {
            try { await writeReport(cell, await readRecord(cell), queuedReport); }
            catch { failures.set(cell.id, "报工字段回写未确认"); }
          }
          stage = "写入更新进度";
          await addAreas(cell, areas);
        } finally {
          await closeRecord();
        }
      } catch {
        failures.set(cell.id, `${stage}失败`);
      }
    }
  }
  let confirmedVersions = 0;
  if (attempted.size || versionChanges.length) {
    // 石墨在编辑页异步保存。保留该页，用另一个页面重新读取已保存的数据。
    const verification = await task.newPage();
    await verification.goto(url.href);
    const versionIds = versionChanges.map(([id]) => id);
    let confirmed, versions;
    for (let check = 0; check < 3; check++) {
      if (check > 0) await verification.reload();
      view = await readCurrentView(verification, false, versionIds);
      confirmed = new Map(view.records.map(row => [row.id, row]));
      versions = new Map(view.verifiedVersions);
      if (versionChanges.every(([id, value]) => versions.get(id) === value) &&
          [...attempted].every(([id, { report, areas }]) => failures.has(id) || writeConfirmed(confirmed.get(id), report, areas))) break;
    }
    for (const [id, { report, areas }] of attempted) {
      if (writeConfirmed(confirmed.get(id), report, areas)) failures.delete(id);
      else if (!failures.has(id)) failures.set(id, "重新读表后仍缺少目标值");
    }
    for (const [id, value] of versionChanges) {
      if (versions.get(id) === value) confirmedVersions++;
      else if (!failures.has(id)) failures.set(id, "石墨版本写入尚未回读确认");
    }
  }
  for (const id of blockedVersions) {
    if (!failures.has(id)) failures.set(id, "石墨版本栏无法回写");
  }

  const finalPath = path.join(directory, "snapshot.json");
  const temporary = finalPath + ".new";
  try {
    await fs.writeFile(temporary, JSON.stringify({ assignee, capturedAt: started, records: view.records.map(({ number, ...row }) => row), runId }), "utf8");
    await fs.rename(temporary, finalPath);
  } finally {
    await fs.rm(temporary, { force: true });
  }
  const details = failures.size ? `（${[...new Set(failures.values())].join("、")}）` : "";
  const normalized = confirmedVersions ? `，已更正 ${confirmedVersions} 条版本` : "";
  console.log(`石墨同步读取 ${view.records.filter(row => active(row.progress)).length} 条待开始或进行中的事项（扫描 ${view.scanned} 条记录）${normalized}，${failures.size} 条更新待核对或重试${details}。`);
} finally {
  try { await task.finish({ keep: [] }); }
  catch (error) {
    console.warn("石墨同步页面清理结束时工作区不可访问。", error.message);
  }
}

async function readCurrentView(sourcePage, rewriteVersions, versionIds = []) {
  await sourcePage.waitForSelector(".sm-grid-view-container .header-field .field-name", { state: "visible", timeout: 15000 });
  const actual = new URL(await sourcePage.url());
  if (actual.origin !== url.origin || actual.pathname !== url.pathname ||
      actual.searchParams.get("table") !== url.searchParams.get("table") || actual.searchParams.get("view") !== url.searchParams.get("view")) {
    throw new Error("石墨打开了其他数据表或视图。");
  }
  return readView(sourcePage, rewriteVersions, versionIds);
}

async function readView(sourcePage, rewriteVersions, versionIds, reportWrite = null) {
  return sourcePage.evaluate(({ tableId, viewId, assignee, updateAreas, versionAliases, rewriteVersions, versionIds, reportWrite }) => {
    // 复用石墨已加载的表格模型。虚拟单元格只覆盖当前视口，不能用于判断同步结果是否完整。
    const grid = document.querySelector(".sm-grid-view-container");
    const reactKey = grid && Object.keys(grid).find(key => key.startsWith("__reactInternalInstance$") || key.startsWith("__reactFiber$"));
    let component = reactKey && grid[reactKey];
    let app;
    for (; component; component = component.return) {
      const candidate = component.stateNode?.ca;
      if (typeof candidate?.getActiveTable === "function" && typeof candidate.getActiveView === "function") {
        app = candidate;
        break;
      }
    }

    const table = app?.getActiveTable();
    const view = app?.getActiveView();
    if (!table?.isInited?.() || !view?.isInited?.() || table.getGuid() !== tableId || view.getGuid() !== viewId ||
        view.getTable() !== table) {
      throw new Error("无法读取已加载的石墨表格和视图，已保留上次同步结果。");
    }
    const ids = view.getRecords();
    if (!Array.isArray(ids) || new Set(ids).size !== ids.length ||
        ids.some(id => typeof id !== "string" || !id || !table.getRecord(id))) {
      throw new Error("石墨视图的记录未完整载入，已保留上次同步结果。");
    }

    const field = (name, ...types) => {
      const result = table.getFieldByName(name);
      if (!types.includes(result?.getType())) throw new Error(`石墨同步字段「${name}」不存在或类型已变化。`);
      return result;
    };
    const columns = {
      title: field("程序名称", "LongText", "SingleLineText"),
      description: field("任务描述", "LongText", "SingleLineText"),
      assignee: field("任务执行人", "SingleChoice"),
      progress: field("进展", "SingleChoice"),
      customer: field("客户名称", "LongText", "SingleLineText"),
      ticket: field("确认单号", "LongText", "SingleLineText"),
      version: field("版本", "LongText", "SingleLineText"),
      dueDate: field("预计完成日期", "Date"),
      actualFinishDate: field("实际完成日期", "Date"),
      updateDirectory: field("更新目录", "LongText", "SingleLineText"),
      progressPercent: field("进度百分比", "Percent"),
      updateProgress: field("更新进度", "MultipleChoice")
    };
    const options = field => Object.values(field.getProps().choices ?? {});
    const ownerIds = new Set(options(columns.assignee).filter(option => option.name?.trim() === assignee).map(option => option.guid));
    const progressLabels = new Set(options(columns.progress).map(option => option.name));
    if (!ownerIds.size || !progressLabels.has("待开始") || !progressLabels.has("进行中")) {
      throw new Error("石墨执行人或进展选项已变化，已保留上次同步结果。");
    }
    const availableAreas = new Set(options(columns.updateProgress).map(option => option.name?.trim()));
    if (updateAreas.some(area => !availableAreas.has(area))) throw new Error("石墨「更新进度」缺少同步选项，已保留上次同步结果。");

    const read = (id, field) => {
      const type = field.getType();
      const value = table.getValue(id, field.getGuid());
      const choice = key => field.getProps().choices?.[key]?.name?.trim();
      if (type === "MultipleChoice") {
        if (value == null || value === "") return [];
        if (Array.isArray(value)) {
          const names = value.map(choice);
          if (names.every(Boolean)) return [...new Set(names)];
        }
        throw new Error(`无法解析石墨「${field.getName()}」的多选值，已保留上次同步结果。`);
      }
      if (value == null || value === "") return null;
      if (type === "SingleChoice") {
        const name = choice(value);
        if (name) return name;
      } else if (type === "Date" && Number.isFinite(value)) {
        // 石墨日期是从 1899-12-30 起算的日序号，按日历日转换。
        const date = new Date(Date.UTC(1899, 11, 30) + Math.floor(value) * 86400000);
        if (Number.isFinite(date.getTime())) return date.toISOString().slice(0, 10);
      } else if (type === "Percent" && Number.isFinite(value)) {
        return Number((value * 100).toPrecision(15));
      } else if ((type === "LongText" || type === "SingleLineText") && typeof value === "string") {
        return value.trim() || null;
      }
      throw new Error(`无法解析石墨「${field.getName()}」的值，已保留上次同步结果。`);
    };

    const records = [];
    for (const [index, id] of ids.entries()) {
      if (!ownerIds.has(table.getValue(id, columns.assignee.getGuid()))) continue;
      const row = Object.fromEntries(Object.entries(columns).map(([key, field]) => [key, read(id, field)]));
      if (row.progress) records.push({ ...row, id, number: index + 1, title: row.title || "未命名需求" });
    }
    const versionField = columns.version.getGuid();
    if (reportWrite) {
      const { report, areas } = reportWrite;
      const id = report.recordId;
      const row = records.find(record => record.id === id);
      const version = value => versionAliases[value?.trim()] ?? value?.trim();
      const text = value => (value ?? "").replace(/\r\n?/g, "\n").trim();
      const directory = text(report.updateDirectory);
      const complete = row?.progress === "已完成" && row.progressPercent === 100 &&
        row.actualFinishDate === report.actualFinishDate && text(row.updateDirectory) === directory;
      if (!row || row.assignee !== report.assignee || version(row.version) !== version(report.expectedVersion) ||
          (!complete && (!["待开始", "进行中"].includes(row.progress) || ![report.priorPercent, 100].includes(row.progressPercent) ||
          ![report.priorFinishDate, report.actualFinishDate].includes(row.actualFinishDate) ||
          ![text(report.priorDirectory), directory].includes(text(row.updateDirectory))))) {
        return { reportError: "记录已转派或报工字段已变化，请核对石墨" };
      }
      const fields = [columns.progress, columns.progressPercent, columns.actualFinishDate, columns.updateDirectory, columns.updateProgress];
      if (app.isEditable?.() !== true || view.hasEditPermission?.() !== true || table.isSyncedTable?.() !== false ||
          fields.some(column => column.isSynced) || typeof app.getAdvancedPermission !== "function" ||
          app.getAdvancedPermission(tableId) || typeof app.updateValues !== "function") return { reportSubmitted: false };
      const choiceId = (column, name) => {
        const matches = options(column).filter(option => option.name?.trim() === name);
        if (matches.length !== 1) throw new Error("石墨选项缺失或重复。");
        return matches[0].guid;
      };
      const destinations = [...new Set([...row.updateProgress, ...areas, ...(report.requiresDefaultUpdates ? ["88", "测试区"] : [])])];
      if (destinations.some(area => !row.updateProgress.includes(area) && !updateAreas.includes(area)))
        return { reportError: "石墨更新区域无效" };
      const serial = (Date.parse(report.actualFinishDate + "T00:00:00Z") - Date.UTC(1899, 11, 30)) / 86400000;
      if (!Number.isInteger(serial)) return { reportError: "报工日期无效" };
      // 用石墨自身的编辑命令一次更新同一行，避免虚拟行滚动和逐字段保存产生部分写入。
      app.updateValues(tableId, { [id]: {
        [columns.progress.getGuid()]: choiceId(columns.progress, "已完成"),
        [columns.progressPercent.getGuid()]: 1,
        [columns.actualFinishDate.getGuid()]: serial,
        [columns.updateDirectory.getGuid()]: report.updateDirectory,
        [columns.updateProgress.getGuid()]: destinations.map(area => choiceId(columns.updateProgress, area))
      } });
      return { reportSubmitted: true };
    }
    const verifiedVersions = versionIds.map(id => [id, table.getValue(id, versionField) ?? null]);
    let versionChanges = [];
    let blockedVersions = [];
    if (rewriteVersions) {
      const matches = table.getRecords().flatMap(record => {
        const version = table.getValue(record.guid, versionField);
        return typeof version === "string" && Object.hasOwn(versionAliases, version) ? [[record.guid, versionAliases[version]]] : [];
      });
      if (matches.length) {
        if (app.isEditable?.() === true && view.hasEditPermission?.() === true && table.isSyncedTable?.() === false && !columns.version.isSynced &&
            typeof app.getAdvancedPermission === "function" && !app.getAdvancedPermission(tableId) && typeof app.updateValues === "function") {
          // 通过石墨自身的批量编辑命令，只提交版本栏的完整别名。
          try {
            app.updateValues(tableId, Object.fromEntries(matches.map(([id, value]) => [id, { [versionField]: value }])));
            versionChanges = matches;
          } catch {
            blockedVersions = matches.map(([id]) => id);
          }
        } else {
          blockedVersions = matches.map(([id]) => id);
        }
      }
    }
    return { scanned: ids.length, records, versionChanges, blockedVersions, verifiedVersions };
  }, { tableId: url.searchParams.get("table"), viewId: url.searchParams.get("view"), assignee, updateAreas, versionAliases, rewriteVersions, versionIds, reportWrite });
}

async function scrollGrid(dx, dy) {
  await page.evaluate(async ({ dx, dy }) => {
    const pane = document.querySelector(".grid-view-pane-content.pane-right");
    const viewport = pane?.getBoundingClientRect();
    if (!viewport || viewport.width <= 0 || viewport.height <= 0) throw new Error("石墨数据表滚动区域不可用。");
    const x = (Math.max(0, viewport.left) + Math.min(innerWidth, viewport.right)) / 2;
    const y = (Math.max(0, viewport.top) + Math.min(innerHeight, viewport.bottom)) / 2;
    const target = document.elementFromPoint(x, y);
    if (!target?.closest(".sm-grid-view-container")) throw new Error("石墨滚动区域被遮挡，已保留上次同步结果。");
    // 横纵滚动都会重建虚拟单元格。等这次挂载稳定后，再读下一批记录。
    const settled = new Promise(resolve => {
      let quiet;
      const done = () => {
        clearTimeout(quiet);
        clearTimeout(limit);
        observer.disconnect();
        resolve();
      };
      const resetQuiet = () => { clearTimeout(quiet); quiet = setTimeout(done, 160); };
      const observer = new MutationObserver(resetQuiet);
      observer.observe(pane.parentElement, { childList: true, subtree: true });
      const limit = setTimeout(done, 1200);
      resetQuiet();
    });
    target.dispatchEvent(new WheelEvent("wheel", { deltaX: dx, deltaY: dy, bubbles: true, cancelable: true, clientX: x, clientY: y }));
    await settled;
  }, { dx, dy });
}

async function waitGridWindow() {
  await page.waitForFunction(() => {
    const viewport = document.querySelector(".antiscroll-wrapper")?.getBoundingClientRect();
    return !!viewport && [...document.querySelectorAll(".record-item-parent .record-operator-container")].some(row => {
      const bounds = row.getBoundingClientRect();
      const center = bounds.top + bounds.height / 2;
      return bounds.height > 0 && center >= viewport.top && center <= viewport.bottom;
    });
  }, undefined, { timeout: 5000 });
}

function readGridWindow() {
  return page.evaluate(() => {
    const viewport = document.querySelector(".antiscroll-wrapper")?.getBoundingClientRect();
    if (!viewport) throw new Error("石墨数据表滚动区域不可用。");
    return [...document.querySelectorAll(".record-item-parent .record-operator-container")].flatMap(operator => {
      const bounds = operator.getBoundingClientRect();
      const center = bounds.top + bounds.height / 2;
      if (!bounds.height || center < viewport.top || center > viewport.bottom) return [];
      const id = operator.dataset.recordGuid;
      const number = Number(operator.querySelector(".record-number .num")?.textContent);
      return id && Number.isInteger(number) && number > 0 ? [{ id, number, height: bounds.height }] : [];
    }).sort((a, b) => a.number - b.number);
  });
}

async function positionRecord(cell) {
  for (let attempt = 0; attempt < 8; attempt++) {
    await waitGridWindow();
    const visible = await readGridWindow();
    const match = visible.find(row => row.number === cell.number);
    if (match) {
      if (match.id !== cell.id) throw new Error("石墨记录顺序已变化，已保留上次同步结果。");
      return;
    }
    const middle = visible[Math.floor(visible.length / 2)];
    if (!middle) throw new Error("无法定位石墨需求记录。");
    const offset = Math.round((cell.number - middle.number) * middle.height);
    await scrollGrid(0, offset);
  }
  throw new Error("无法定位指定的石墨需求记录，已保留上次同步结果。");
}

async function openRecord(id) {
  const point = await page.evaluate(recordId => {
    const operator = [...document.querySelectorAll(".record-operator-container")].find(el => el.dataset.recordGuid === recordId);
    const bounds = operator?.getBoundingClientRect();
    return bounds && { x: bounds.left + Math.min(30, bounds.width / 2), y: bounds.top + bounds.height / 2 };
  }, id);
  if (!point) throw new Error("找不到要读取的石墨记录。");
  await page.mouse.move(point.x, point.y, { label: "定位指定的石墨记录" });
  const button = await page.evaluate(recordId => {
    const target = [...document.querySelectorAll(".record-operator-container:hover .expand-record")]
      .filter(el => el.getBoundingClientRect().width > 0 && el.closest(".record-operator-container").dataset.recordGuid === recordId).at(-1);
    const bounds = target?.getBoundingClientRect();
    return bounds && { x: bounds.left + bounds.width / 2, y: bounds.top + bounds.height / 2 };
  }, id);
  if (!button) throw new Error("无法展开石墨记录详情。");
  await page.mouse.click(button.x, button.y, { label: "打开石墨需求详情" });
  // 虚拟网格会在详情打开后才渲染对应行的 active 标记。
  await page.waitForFunction(recordId => {
    const selected = [...document.querySelectorAll(".record-item-parent.active")];
    return selected.length > 0 && selected.every(row => row.dataset.recordGuid === recordId) &&
      [...document.querySelectorAll(".record-editor-fixed .field-label")].some(label => label.getBoundingClientRect().width > 0);
  }, id, { timeout: 6000 });
}

async function closeRecord() {
  await page.keyboard.press("Escape");
  if (await page.evaluate(() => [...document.querySelectorAll(".record-editor-fixed .field-label")].some(el => el.getBoundingClientRect().width > 0))) {
    await page.keyboard.press("Escape");
  }
  await page.waitForSelector(".record-editor-fixed .field-label", { state: "hidden", timeout: 5000 });
}

async function readRecord(cell) {
  const values = await page.evaluate(recordId => {
    const selected = [...document.querySelectorAll(".record-item-parent.active")];
    if (!selected.length || selected.some(row => row.dataset.recordGuid !== recordId)) throw new Error("打开的记录与石墨记录标识不一致。");
    return Object.fromEntries([...document.querySelectorAll(".record-editor-fixed .field-label")]
    .filter(label => label.getBoundingClientRect().width > 0).map(label => {
      const name = label.innerText.trim();
      const box = label.nextElementSibling;
      if (name === "更新进度") {
        const wrapper = box?.querySelector(".input-wrap");
        if (!wrapper) throw new Error("石墨更新进度控件不可用。");
        const tags = [...wrapper.querySelectorAll("div")].filter(tag => !tag.childElementCount && !tag.closest(".choice-popup"));
        return [name, tags.map(tag => tag.textContent.trim()).filter(Boolean)];
      }
      const input = box?.querySelector("input,textarea");
      const text = input?.placeholder?.startsWith("yyyy/") ? box?.querySelector("span")?.textContent :
        input ? input.value : box?.querySelector(".input-wrap")?.textContent;
      return [name, text?.trim() || null];
    }));
  }, cell.id);
  if (["任务执行人", "进展", "版本", "预计完成日期", "实际完成日期", "进度百分比", "更新目录", "更新进度"]
      .some(field => !Object.hasOwn(values, field))) throw new Error("石墨需求详情缺少同步字段。");
  const date = field => {
    if (!values[field]) return null;
    const match = /^(\d{4})[-/.](\d{1,2})[-/.](\d{1,2})(?:\s|$)/.exec(values[field]);
    if (!match) throw new Error("无法解析石墨日期字段。");
    return [match[1], match[2].padStart(2, "0"), match[3].padStart(2, "0")].join("-");
  };
  const percent = values["进度百分比"];
  const progressPercent = percent ? Number(percent.replace(/%$/, "")) : null;
  if (progressPercent !== null && !Number.isFinite(progressPercent)) throw new Error("无法解析石墨进度百分比。");
  return { id: cell.id, title: cell.title || "未命名需求", assignee: values["任务执行人"], description: values["任务描述"],
    customer: values["客户名称"], ticket: values["确认单号"], version: values["版本"], dueDate: date("预计完成日期"),
    progress: values["进展"], progressPercent, actualFinishDate: date("实际完成日期"),
    updateDirectory: values["更新目录"], updateProgress: values["更新进度"] };
}

async function inputFor(field, child) {
  const matched = await page.evaluate(name => {
    const label = [...document.querySelectorAll(".record-editor-fixed .field-label")].find(el => el.innerText.trim() === name && el.getBoundingClientRect().width > 0);
    for (const element of document.querySelectorAll("[data-chrono-smes-input]")) element.removeAttribute("data-chrono-smes-input");
    label?.nextElementSibling?.setAttribute("data-chrono-smes-input", "");
    label?.nextElementSibling?.scrollIntoView({ block: "center", behavior: "instant" });
    return !!label?.nextElementSibling;
  }, field);
  if (!matched) throw new Error("石墨回写字段缺失。");
  return `[data-chrono-smes-input] ${child}`;
}

async function clickEditorChoice(selector, label) {
  const hitPoint = selector => {
    const element = document.querySelector(selector);
    const bounds = element?.getBoundingClientRect();
    if (!bounds?.width || !bounds.height) return null;
    const x = bounds.left + bounds.width / 2;
    const y = bounds.top + bounds.height / 2;
    return element.contains(document.elementFromPoint(x, y)) ? { x, y } : null;
  };
  // 详情面板展开和内部滚动期间，字段的中心点可能还没有落在可点击区域。
  await page.waitForFunction(hitPoint, selector, { timeout: 6000 });
  const point = await page.evaluate(hitPoint, selector);
  if (!point) throw new Error("石墨选项已移出可点击区域。");
  await page.mouse.click(point.x, point.y, { label });
}

async function selectOption(field, label) {
  const control = await inputFor(field, ".input-wrap");
  const popup = "[data-chrono-smes-input] .choice-popup";
  if (!await page.evaluate(selector => !!document.querySelector(selector)?.getClientRects().length, popup)) {
    await clickEditorChoice(control, `打开${field}选项`);
  }
  await page.waitForSelector(popup, { state: "visible", timeout: 5000 });
  const target = await page.evaluate(({ popup, label }) => {
    const selector = "[data-chrono-smes-choice]";
    for (const element of document.querySelectorAll(selector)) element.removeAttribute("data-chrono-smes-choice");
    const candidates = [...document.querySelectorAll(`${popup} div`)].filter(el =>
      !el.childElementCount && el.textContent.trim() === label && el.getBoundingClientRect().width > 0);
    if (candidates.length !== 1) return false;
    candidates[0].setAttribute("data-chrono-smes-choice", "");
    return true;
  }, { popup, label });
  if (!target) throw new Error(`石墨未找到唯一的「${label}」选项。`);
  await clickEditorChoice(`${popup} [data-chrono-smes-choice]`, `标记石墨${label}`);
  if (field === "更新进度") {
    await clickEditorChoice(".record-editor-fixed .field-label:has(+ [data-chrono-smes-input])", "提交已选更新标签");
    await page.waitForSelector(popup, { state: "hidden", timeout: 5000 });
  }
}

async function addAreas(cell, areas) {
  for (const area of new Set(areas)) {
    if (!updateAreas.includes(area)) throw new Error("石墨更新区域无效。");
    const before = await readRecord(cell);
    if (before.assignee !== assignee) throw new Error("石墨记录已转派。");
    if (before.updateProgress.includes(area)) continue;
    await selectOption("更新进度", area);
    const after = await readRecord(cell);
    if (![...before.updateProgress, area].every(value => after.updateProgress.includes(value))) {
      throw new Error("石墨更新进度尚未回读确认。");
    }
  }
}

function reportFieldsMatch(row, report) {
  return row.progressPercent === 100 && row.actualFinishDate === report.actualFinishDate &&
    plain(row.updateDirectory) === plain(report.updateDirectory);
}

function normalizeVersion(value) {
  const version = value?.trim();
  return Object.hasOwn(versionAliases, version) ? versionAliases[version] : version;
}

function reportMatches(row, report) {
  return normalizeVersion(row.version) === normalizeVersion(report.expectedVersion) &&
    row.progress === "已完成" && reportFieldsMatch(row, report) &&
    (!report.requiresDefaultUpdates || reportAreas.every(area => row.updateProgress.includes(area)));
}

function writeConfirmed(row, report, areas) {
  return !!row && (!report || reportMatches(row, report)) && areas.every(area => row.updateProgress.includes(area));
}

async function writeReport(cell, row, report) {
  const completed = row.progress === "已完成" && reportFieldsMatch(row, report);
  const expectedVersion = normalizeVersion(report.expectedVersion);
  if (row.assignee !== report.assignee || normalizeVersion(row.version) !== expectedVersion ||
      (!completed && (!active(row.progress) || ![report.priorPercent, 100].includes(row.progressPercent) ||
        ![report.priorFinishDate, report.actualFinishDate].includes(row.actualFinishDate) ||
        ![plain(report.priorDirectory), plain(report.updateDirectory)].includes(plain(row.updateDirectory))))) {
    throw new Error("石墨记录已转派或字段已由其他人更新。");
  }

  if (plain(row.updateDirectory) !== plain(report.updateDirectory)) {
    const field = await inputFor("更新目录", "textarea");
    await page.fill(field, report.updateDirectory);
    await page.press(field, "Tab");
  }
  if (row.actualFinishDate !== report.actualFinishDate) {
    const field = await inputFor("实际完成日期", "input");
    await page.click(field, { label: "打开实际完成日期" });
    await page.fill(field, report.actualFinishDate.replaceAll("-", "/"));
    await page.press(field, "Enter");
  }
  if (row.progressPercent !== 100) {
    const field = await inputFor("进度百分比", "input");
    await page.fill(field, "100");
    await page.press(field, "Tab");
  }
  const before = await readRecord(cell);
  if (before.assignee !== report.assignee || normalizeVersion(before.version) !== expectedVersion || !reportFieldsMatch(before, report) ||
      (before.progress !== "已完成" && !active(before.progress))) {
    throw new Error("报工字段尚未写入，保留原进展。");
  }
  if (report.requiresDefaultUpdates) await addAreas(cell, reportAreas);
  const updated = await readRecord(cell);
  if (updated.assignee !== report.assignee || normalizeVersion(updated.version) !== expectedVersion || !reportFieldsMatch(updated, report) ||
      (updated.progress !== "已完成" && !active(updated.progress))) throw new Error("石墨报工字段已变化。");
  if (active(updated.progress)) await selectOption("进展", "已完成");
  if (!reportMatches(await readRecord(cell), report)) throw new Error("石墨报工回读不一致。");
}
