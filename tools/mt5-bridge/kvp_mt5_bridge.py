#!/usr/bin/env python3
"""
KVP Local MetaTrader 5 Bridge (for Exness MT5 and any other MT5 broker).

Exness does not expose a direct public retail REST/WebSocket API key; its official
programmatic trading interface is MetaTrader 5 (MetaQuotes' official `MetaTrader5`
Python package). This bridge runs locally on 127.0.0.1 and talks directly to your
installed Exness MT5 terminal.

Requirements (Windows, Python 3.9+):
    pip install MetaTrader5

Usage:
    python kvp_mt5_bridge.py --port 18555
    # Optional explicit login (otherwise attaches to your already-logged-in MT5 terminal):
    set KVP_MT5_PASSWORD=your_password
    set KVP_MT5_TOKEN=optional_bearer_token
    python kvp_mt5_bridge.py --login 12345678 --server Exness-MT5Trial
"""

from __future__ import annotations

import argparse
import hmac
import json
import os
import sys
import threading
import time
from datetime import datetime, timezone
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from typing import Any
from urllib.parse import parse_qs, urlparse

try:
    import MetaTrader5 as mt5
except ImportError as exc:
    sys.stderr.write(
        "ERROR: Python package 'MetaTrader5' is not installed.\n"
        "Install it with:  pip install MetaTrader5\n"
    )
    raise SystemExit(2) from exc

MT5_LOCK = threading.Lock()
AUTH_TOKEN = ""
INIT_OPTS: dict[str, Any] = {}

TF_MAP = {
    "1m": mt5.TIMEFRAME_M1,
    "5m": mt5.TIMEFRAME_M5,
    "15m": mt5.TIMEFRAME_M15,
    "30m": mt5.TIMEFRAME_M30,
    "1h": mt5.TIMEFRAME_H1,
    "4h": mt5.TIMEFRAME_H4,
    "1d": mt5.TIMEFRAME_D1,
}

ORDER_TYPE_NAMES = {
    mt5.ORDER_TYPE_BUY_LIMIT: (True, "limit"),
    mt5.ORDER_TYPE_SELL_LIMIT: (False, "limit"),
    mt5.ORDER_TYPE_BUY_STOP: (True, "stop"),
    mt5.ORDER_TYPE_SELL_STOP: (False, "stop"),
    mt5.ORDER_TYPE_BUY_STOP_LIMIT: (True, "stop"),
    mt5.ORDER_TYPE_SELL_STOP_LIMIT: (False, "stop"),
}


def ensure_connected() -> None:
    if mt5.terminal_info() is not None and mt5.account_info() is not None:
        return
    kwargs: dict[str, Any] = {}
    if INIT_OPTS.get("path"):
        kwargs["path"] = INIT_OPTS["path"]
    if INIT_OPTS.get("login"):
        kwargs["login"] = int(INIT_OPTS["login"])
    if INIT_OPTS.get("password"):
        kwargs["password"] = INIT_OPTS["password"]
    if INIT_OPTS.get("server"):
        kwargs["server"] = INIT_OPTS["server"]
    if not mt5.initialize(**kwargs):
        code, msg = mt5.last_error()
        raise RuntimeError(f"MT5 initialize failed ({code}): {msg}")


def filling_mode_candidates(symbol_info: Any) -> list[int]:
    # Exness Standard/Raw/Zero/Pro may prefer FOK, IOC, or RETURN depending on account/instrument.
    mask = int(getattr(symbol_info, "filling_mode", 0) or 0)
    out: list[int] = []
    if mask & 2:  # SYMBOL_FILLING_IOC
        out.append(mt5.ORDER_FILLING_IOC)
    if mask & 1:  # SYMBOL_FILLING_FOK
        out.append(mt5.ORDER_FILLING_FOK)
    out.append(mt5.ORDER_FILLING_RETURN)
    for m in (mt5.ORDER_FILLING_IOC, mt5.ORDER_FILLING_FOK, mt5.ORDER_FILLING_RETURN):
        if m not in out:
            out.append(m)
    return out


def send_with_filling(req: dict[str, Any], symbol_info: Any) -> Any:
    last_res = None
    for mode in filling_mode_candidates(symbol_info):
        attempt = dict(req)
        attempt["type_filling"] = mode
        res = mt5.order_send(attempt)
        last_res = res
        if res is None:
            continue
        if res.retcode in (mt5.TRADE_RETCODE_DONE, mt5.TRADE_RETCODE_PLACED, mt5.TRADE_RETCODE_DONE_PARTIAL):
            return res
        if res.retcode != mt5.TRADE_RETCODE_INVALID_FILL:
            return res
    return last_res


def check_result(res: Any, action: str) -> Any:
    if res is None:
        code, msg = mt5.last_error()
        raise RuntimeError(f"MT5 {action} returned None ({code}): {msg}")
    if res.retcode not in (mt5.TRADE_RETCODE_DONE, mt5.TRADE_RETCODE_PLACED, mt5.TRADE_RETCODE_DONE_PARTIAL):
        raise RuntimeError(f"MT5 {action} rejected ({res.retcode}): {res.comment}")
    return res


def close_positions_for_symbol(symbol: str) -> int:
    positions = mt5.positions_get(symbol=symbol) or []
    closed = 0
    info = mt5.symbol_info(symbol)
    tick = mt5.symbol_info_tick(symbol)
    if info is None or tick is None:
        raise RuntimeError(f"Symbol {symbol} not available")
    for p in positions:
        is_buy_pos = p.type == mt5.POSITION_TYPE_BUY
        req = {
            "action": mt5.TRADE_ACTION_DEAL,
            "symbol": symbol,
            "position": int(p.ticket),
            "volume": float(p.volume),
            "type": mt5.ORDER_TYPE_SELL if is_buy_pos else mt5.ORDER_TYPE_BUY,
            "price": float(tick.bid if is_buy_pos else tick.ask),
            "deviation": 30,
            "magic": 202612,
            "comment": "KVP close",
            "type_time": mt5.ORDER_TIME_GTC,
        }
        check_result(send_with_filling(req, info), "close")
        closed += 1
    return closed


def handle_get(path: str, qs: dict[str, list[str]]) -> tuple[int, Any]:
    def q(name: str, default: str = "") -> str:
        vals = qs.get(name)
        return vals[0] if vals else default

    ensure_connected()
    if path in ("/health", "/account"):
        a = mt5.account_info()
        if a is None:
            raise RuntimeError("No active MT5 account")
        mode_map = {mt5.ACCOUNT_TRADE_MODE_DEMO: "demo", mt5.ACCOUNT_TRADE_MODE_CONTEST: "contest", mt5.ACCOUNT_TRADE_MODE_REAL: "real"}
        return 200, {
            "ok": True,
            "connected": True,
            "login": int(a.login),
            "name": str(a.name),
            "server": str(a.server),
            "company": str(a.company),
            "currency": str(a.currency),
            "leverage": int(a.leverage),
            "balance": float(a.balance),
            "equity": float(a.equity),
            "marginFree": float(a.margin_free),
            "profit": float(a.profit),
            "tradeMode": mode_map.get(a.trade_mode, "demo"),
        }

    if path == "/symbols":
        syms = mt5.symbols_get() or []
        out = []
        for s in syms:
            if getattr(s, "trade_mode", 0) == mt5.SYMBOL_TRADE_MODE_DISABLED:
                continue
            out.append({
                "symbol": str(s.name),
                "description": str(s.description or s.name),
                "digits": int(s.digits),
                "point": float(s.point),
                "tickSize": float(s.trade_tick_size or s.point),
                "volumeStep": float(s.volume_step or 0.01),
                "volumeMin": float(s.volume_min or 0.01),
                "contractSize": float(s.trade_contract_size or 1.0),
                "currencyBase": str(s.currency_base or ""),
                "currencyProfit": str(s.currency_profit or ""),
                "path": str(s.path or ""),
            })
        return 200, out

    if path == "/quote":
        sym = q("symbol")
        if not sym:
            return 400, {"error": "symbol is required"}
        mt5.symbol_select(sym, True)
        t = mt5.symbol_info_tick(sym)
        if t is None:
            return 404, {"error": f"No tick for {sym}"}
        return 200, {
            "symbol": sym,
            "bid": float(t.bid),
            "ask": float(t.ask),
            "last": float(t.last),
            "volume": float(t.volume_real or t.volume or 0),
            "timeMs": int(t.time_msc or (t.time * 1000)),
        }

    if path == "/candles":
        sym = q("symbol")
        tf = TF_MAP.get(q("tf", "1m"), mt5.TIMEFRAME_M1)
        from_ms = int(q("from", "0") or 0)
        to_ms = int(q("to", str(int(time.time() * 1000))) or int(time.time() * 1000))
        mt5.symbol_select(sym, True)
        dt_from = datetime.fromtimestamp(max(0, from_ms) / 1000.0, tz=timezone.utc)
        dt_to = datetime.fromtimestamp(max(from_ms + 1000, to_ms) / 1000.0, tz=timezone.utc)
        rates = mt5.copy_rates_range(sym, tf, dt_from, dt_to)
        if rates is None:
            return 200, []
        out = [
            {
                "timeMs": int(r["time"]) * 1000,
                "open": float(r["open"]),
                "high": float(r["high"]),
                "low": float(r["low"]),
                "close": float(r["close"]),
                "volume": float(r["real_volume"] if r["real_volume"] > 0 else r["tick_volume"]),
            }
            for r in rates
        ]
        return 200, out

    if path == "/ticks":
        sym = q("symbol")
        from_ms = int(q("from", "0") or 0)
        to_ms = int(q("to", str(int(time.time() * 1000))) or int(time.time() * 1000))
        limit = min(100000, max(1, int(q("limit", "50000") or 50000)))
        mt5.symbol_select(sym, True)
        dt_from = datetime.fromtimestamp(max(0, from_ms) / 1000.0, tz=timezone.utc)
        dt_to = datetime.fromtimestamp(max(from_ms + 1000, to_ms) / 1000.0, tz=timezone.utc)
        ticks = mt5.copy_ticks_range(sym, dt_from, dt_to, mt5.COPY_TICKS_ALL)
        if ticks is None:
            return 200, []
        out = []
        for t in ticks[:limit]:
            out.append({
                "timeMs": int(t["time_msc"]),
                "bid": float(t["bid"]),
                "ask": float(t["ask"]),
                "last": float(t["last"]),
                "volume": float(t["volume_real"] if t["volume_real"] > 0 else t["volume"]),
                "flags": int(t["flags"]),
            })
        return 200, out

    if path == "/positions":
        sym = q("symbol")
        positions = (mt5.positions_get(symbol=sym) if sym else mt5.positions_get()) or []
        agg: dict[str, dict[str, Any]] = {}
        for p in positions:
            signed = float(p.volume) if p.type == mt5.POSITION_TYPE_BUY else -float(p.volume)
            entry = agg.setdefault(p.symbol, {"symbol": p.symbol, "size": 0.0, "notional": 0.0, "absVol": 0.0, "profit": 0.0})
            entry["size"] += signed
            entry["notional"] += float(p.price_open) * float(p.volume)
            entry["absVol"] += float(p.volume)
            entry["profit"] += float(p.profit) + float(p.swap)
        out = [
            {
                "symbol": v["symbol"],
                "size": v["size"],
                "avgPrice": (v["notional"] / v["absVol"]) if v["absVol"] > 0 else 0.0,
                "profit": v["profit"],
            }
            for v in agg.values()
            if abs(v["size"]) > 1e-9
        ]
        return 200, out

    if path == "/orders":
        sym = q("symbol")
        orders = (mt5.orders_get(symbol=sym) if sym else mt5.orders_get()) or []
        out = []
        for o in orders:
            buy, kind = ORDER_TYPE_NAMES.get(o.type, (True, "limit"))
            out.append({
                "orderId": str(int(o.ticket)),
                "comment": str(o.comment or ""),
                "symbol": str(o.symbol),
                "buy": buy,
                "type": kind,
                "price": float(o.price_open),
                "volume": float(o.volume_initial),
                "filled": float(max(0.0, o.volume_initial - o.volume_current)),
            })
        return 200, out

    if path.startswith("/order/"):
        ticket = int(path.split("/", 2)[2])
        hist = mt5.history_orders_get(ticket=ticket) or []
        if not hist:
            return 200, {"status": "", "filled": 0.0, "avgPrice": 0.0}
        o = hist[-1]
        state_map = {
            mt5.ORDER_STATE_FILLED: "Filled",
            mt5.ORDER_STATE_CANCELED: "Canceled",
            mt5.ORDER_STATE_EXPIRED: "Canceled",
            mt5.ORDER_STATE_REJECTED: "Rejected",
        }
        return 200, {
            "status": state_map.get(o.state, ""),
            "filled": float(max(0.0, o.volume_initial - o.volume_current)),
            "avgPrice": float(o.price_current or o.price_open),
        }

    return 404, {"error": "not found"}


def handle_post(path: str, qs: dict[str, list[str]], body: dict[str, Any]) -> tuple[int, Any]:
    ensure_connected()
    if path == "/close":
        sym = (qs.get("symbol") or [body.get("symbol", "")])[0]
        if not sym:
            return 400, {"error": "symbol is required"}
        return 200, {"closed": close_positions_for_symbol(sym)}

    if path == "/order":
        sym = str(body["symbol"])
        side = str(body["side"]).lower()
        otype = str(body.get("type", "market")).lower()
        vol = float(body["volume"])
        price = float(body.get("price") or 0.0)
        sl = float(body.get("sl") or 0.0)
        tp = float(body.get("tp") or 0.0)
        comment = str(body.get("comment") or "KVP")[:31]
        buy = side == "buy"

        mt5.symbol_select(sym, True)
        info = mt5.symbol_info(sym)
        tick = mt5.symbol_info_tick(sym)
        if info is None or tick is None:
            raise RuntimeError(f"Symbol {sym} not available")

        if otype == "market":
            req = {
                "action": mt5.TRADE_ACTION_DEAL,
                "symbol": sym,
                "volume": vol,
                "type": mt5.ORDER_TYPE_BUY if buy else mt5.ORDER_TYPE_SELL,
                "price": float(tick.ask if buy else tick.bid),
                "deviation": 30,
                "magic": 202612,
                "comment": comment,
                "type_time": mt5.ORDER_TIME_GTC,
            }
            if sl > 0:
                req["sl"] = sl
            if tp > 0:
                req["tp"] = tp
            res = check_result(send_with_filling(req, info), "market order")
            return 200, {"orderId": str(int(res.order or res.deal))}

        mt5_type = (
            (mt5.ORDER_TYPE_BUY_LIMIT if buy else mt5.ORDER_TYPE_SELL_LIMIT)
            if otype == "limit"
            else (mt5.ORDER_TYPE_BUY_STOP if buy else mt5.ORDER_TYPE_SELL_STOP)
        )
        req = {
            "action": mt5.TRADE_ACTION_PENDING,
            "symbol": sym,
            "volume": vol,
            "type": mt5_type,
            "price": price,
            "magic": 202612,
            "comment": comment,
            "type_time": mt5.ORDER_TIME_GTC,
            "type_filling": mt5.ORDER_FILLING_RETURN,
        }
        if sl > 0:
            req["sl"] = sl
        if tp > 0:
            req["tp"] = tp
        res = check_result(send_with_filling(req, info), "pending order")
        return 200, {"orderId": str(int(res.order))}

    return 404, {"error": "not found"}


def handle_put(path: str, body: dict[str, Any]) -> tuple[int, Any]:
    ensure_connected()
    if not path.startswith("/order/"):
        return 404, {"error": "not found"}
    ticket = int(path.split("/", 2)[2])
    orders = mt5.orders_get(ticket=ticket) or []
    if not orders:
        raise RuntimeError(f"Order {ticket} not found")
    o = orders[0]
    new_price = float(body.get("price") or o.price_open)
    new_vol = float(body.get("volume") or o.volume_current)
    # MT5 cannot change pending order volume in place: cancel and recreate when volume changed.
    if abs(new_vol - float(o.volume_current)) > 1e-8:
        buy, kind = ORDER_TYPE_NAMES.get(o.type, (True, "limit"))
        check_result(mt5.order_send({"action": mt5.TRADE_ACTION_REMOVE, "order": ticket}), "cancel for replace")
        return handle_post(
            "/order",
            {},
            {
                "symbol": o.symbol,
                "side": "buy" if buy else "sell",
                "type": kind,
                "volume": new_vol,
                "price": new_price,
                "sl": float(o.sl or 0),
                "tp": float(o.tp or 0),
                "comment": str(o.comment or "KVP"),
            },
        )
    req = {
        "action": mt5.TRADE_ACTION_MODIFY,
        "order": ticket,
        "symbol": o.symbol,
        "price": new_price,
        "sl": float(o.sl or 0),
        "tp": float(o.tp or 0),
        "type_time": mt5.ORDER_TIME_GTC,
    }
    check_result(mt5.order_send(req), "modify order")
    return 200, {"orderId": str(ticket)}


def handle_delete(path: str, qs: dict[str, list[str]]) -> tuple[int, Any]:
    ensure_connected()
    if path.startswith("/order/"):
        ticket = int(path.split("/", 2)[2])
        check_result(mt5.order_send({"action": mt5.TRADE_ACTION_REMOVE, "order": ticket}), "cancel order")
        return 200, {"ok": True}
    if path == "/orders":
        sym = (qs.get("symbol") or [""])[0]
        orders = (mt5.orders_get(symbol=sym) if sym else mt5.orders_get()) or []
        for o in orders:
            check_result(mt5.order_send({"action": mt5.TRADE_ACTION_REMOVE, "order": int(o.ticket)}), "cancel all")
        return 200, {"canceled": len(orders)}
    return 404, {"error": "not found"}


class Handler(BaseHTTPRequestHandler):
    def log_message(self, fmt: str, *args: Any) -> None:
        return  # quiet by default

    def _authorized(self) -> bool:
        if not AUTH_TOKEN:
            return True
        hdr = self.headers.get("Authorization", "")
        if not hdr.startswith("Bearer "):
            return False
        return hmac.compare_digest(hdr[7:].strip(), AUTH_TOKEN)

    def _send(self, code: int, payload: Any) -> None:
        raw = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(code)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(raw)))
        self.end_headers()
        self.wfile.write(raw)

    def _dispatch(self, method: str) -> None:
        if not self._authorized():
            self._send(HTTPStatus.UNAUTHORIZED, {"error": "unauthorized"})
            return
        parsed = urlparse(self.path)
        qs = parse_qs(parsed.query)
        body: dict[str, Any] = {}
        if method in ("POST", "PUT"):
            length = int(self.headers.get("Content-Length") or 0)
            if length > 0:
                body = json.loads(self.rfile.read(length).decode("utf-8"))
        try:
            with MT5_LOCK:
                if method == "GET":
                    code, data = handle_get(parsed.path, qs)
                elif method == "POST":
                    code, data = handle_post(parsed.path, qs, body)
                elif method == "PUT":
                    code, data = handle_put(parsed.path, body)
                else:
                    code, data = handle_delete(parsed.path, qs)
            self._send(code, data)
        except Exception as exc:
            self._send(400, {"error": str(exc)})

    def do_GET(self) -> None:
        self._dispatch("GET")

    def do_POST(self) -> None:
        self._dispatch("POST")

    def do_PUT(self) -> None:
        self._dispatch("PUT")

    def do_DELETE(self) -> None:
        self._dispatch("DELETE")


def main() -> None:
    global AUTH_TOKEN
    parser = argparse.ArgumentParser(description="KVP Local MetaTrader 5 Bridge (Exness / MT5)")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=18555)
    parser.add_argument("--token", default=os.environ.get("KVP_MT5_TOKEN", ""))
    parser.add_argument("--login", default=os.environ.get("KVP_MT5_LOGIN", ""))
    parser.add_argument("--server", default=os.environ.get("KVP_MT5_SERVER", ""))
    parser.add_argument("--terminal-path", default=os.environ.get("KVP_MT5_PATH", ""))
    args = parser.parse_args()

    AUTH_TOKEN = args.token.strip()
    INIT_OPTS["login"] = args.login.strip()
    INIT_OPTS["server"] = args.server.strip()
    INIT_OPTS["password"] = os.environ.get("KVP_MT5_PASSWORD", "")
    INIT_OPTS["path"] = args.terminal_path.strip()

    with MT5_LOCK:
        try:
            ensure_connected()
            info = mt5.account_info()
            print(f"KVP MT5 Bridge ready on http://{args.host}:{args.port} (account={info.login}, server={info.server})", flush=True)
        except Exception as exc:
            print(f"KVP MT5 Bridge listening on http://{args.host}:{args.port} (waiting for MT5: {exc})", flush=True)

    server = ThreadingHTTPServer((args.host, args.port), Handler)
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        pass
    finally:
        server.server_close()
        mt5.shutdown()


if __name__ == "__main__":
    main()
