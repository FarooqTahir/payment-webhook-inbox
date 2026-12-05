const el = (tag, value, className) => {
  const node = document.createElement(tag);
  if (value !== undefined && value !== null) node.textContent = value;
  if (className) node.className = className;
  return node;
};

const money = (amount, currency) =>
  amount === null || amount === undefined ? "" : `${(amount / 100).toFixed(2)} ${(currency ?? "").toUpperCase()}`;

function table(headers, rows) {
  const t = document.createElement("table");
  const head = document.createElement("tr");
  headers.forEach(h => head.append(el("th", h)));
  const thead = document.createElement("thead");
  thead.append(head);
  const body = document.createElement("tbody");
  rows.forEach(r => body.append(r));
  t.append(thead, body);
  return t;
}

async function renderPayments() {
  const payments = await (await fetch("admin/payments")).json();
  const host = document.getElementById("payments");
  if (payments.length === 0) return;
  host.replaceChildren(table(["Provider", "Payment", "State", "Amount", "Refunded", "History"], payments.map(p => {
    const row = document.createElement("tr");
    const history = el("ol", null, "history");
    p.history.forEach(h => history.append(el("li", `${h.source}: ${h.note}`)));
    const historyCell = document.createElement("td");
    historyCell.append(history);
    row.append(
      el("td", p.provider),
      el("td", p.paymentId, "mono"),
      el("td", p.state, `state ${p.state.toLowerCase()}`),
      el("td", money(p.amount, p.currency)),
      el("td", p.amountRefunded ? money(p.amountRefunded, p.currency) : ""),
      historyCell,
    );
    return row;
  })));
}

async function renderEvents() {
  const events = await (await fetch("admin/events")).json();
  const host = document.getElementById("events");
  if (events.length === 0) return;
  host.replaceChildren(table(["Received", "Provider", "Event", "Type", "Status", "Attempts", "Detail", ""], events.map(e => {
    const row = document.createElement("tr");
    const action = document.createElement("td");
    if (e.status === "Dead") {
      const button = el("button", "Replay", "small");
      button.onclick = async () => {
        await fetch(`admin/events/${e.provider}/${e.eventId}/replay`, { method: "POST" });
        refresh();
      };
      action.append(button);
    }
    row.append(
      el("td", new Date(e.receivedAt).toLocaleTimeString()),
      el("td", e.provider),
      el("td", e.eventId, "mono"),
      el("td", e.type ?? ""),
      el("td", e.status, `ev ${e.status.toLowerCase()}`),
      el("td", e.attempts),
      el("td", e.lastError ?? e.note ?? ""),
      action,
    );
    return row;
  })));
}

async function refresh() {
  await Promise.all([renderPayments(), renderEvents()]);
}

for (const button of document.querySelectorAll("[data-scenario]")) {
  button.onclick = async () => {
    const res = await fetch(`simulate/${button.dataset.scenario}`, { method: "POST" });
    const body = await res.json();
    const results = body.deliveries.map(d => d.result).join(", ");
    document.getElementById("log").textContent = `${body.scenario}: sent ${body.deliveries.length} webhook(s). Responses: ${results}.`;
    setTimeout(refresh, 400);
  };
}

document.getElementById("sweep").onclick = async () => {
  const corrections = await (await fetch("admin/sweep?stuckAfterMinutes=0", { method: "POST" })).json();
  document.getElementById("log").textContent = corrections.length === 0
    ? "Sweep: nothing to correct."
    : `Sweep corrected ${corrections.map(c => `${c.paymentId} from ${c.from} to ${c.to}`).join("; ")}.`;
  refresh();
};

refresh();
setInterval(refresh, 3000);
