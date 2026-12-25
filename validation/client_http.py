"""Replay deterministic local simulator sessions over the public training interface."""
import argparse
import collections
import http.client
import json
from pathlib import Path
import socket
import subprocess
import time
from statistics import median


def check(executable):
    with socket.socket() as sock:
        sock.bind(("127.0.0.1", 0))
        port = sock.getsockname()[1]
    command = ["dotnet", str(executable)] if executable.suffix == ".dll" else [str(executable)]
    command += ["--url", f"http://127.0.0.1:{port}/"]
    proc = subprocess.Popen(command, cwd=executable.parent)
    conn = http.client.HTTPConnection("127.0.0.1", port, timeout=60)
    sizes = []

    def req(path, obj=None, *, method=None, status=200):
        conn.request(method or ("GET" if obj is None else "POST"), path,
                     json.dumps(obj).encode() if obj is not None else None,
                     {"Content-Type": "application/json"})
        res = conn.getresponse()
        body = res.read()
        assert res.status == status, (path, res.status, body[:300])
        if path.endswith("/step") and status == 200:
            sizes.append(len(body))
        return json.loads(body)

    try:
        for _ in range(200):
            assert proc.poll() is None, "KardsSim exited before responding"
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=0.1):
                    break
            except OSError:
                time.sleep(.05)
        meta = req("/ai")
        assert meta["version"] == "CallToArms-1.61-244" and meta["cards"] == 2120, meta
        for suffix, count in [("", 97), ("&collectible=true", 95)]:
            result = req("/cards?set=CallToArms" + suffix)
            assert result["matched"] == result["returned"] == count, result["matched"]
        assert req("/cards?pool=active")["matched"] == 900
        assert req("/")["cards"] == 2120
        print("OK cards /ai")
        known_steps = 0
        types = collections.Counter()
        choices = set()
        traces = Path(__file__).with_name("training-replays.jsonl")
        for line in traces.read_text(encoding="utf-8").splitlines():
            result = json.loads(line)
            spec = result["spec"]
            seed = spec["seed"]
            first = obs = req("/ai/games", spec)
            path = "/ai/games/" + obs["sessionId"]
            assert req(path) == obs
            assert obs["opponent"]["revealedHand"] == []
            assert obs["openingMulligan"] and len(obs["hand"]) == 4 and len(obs["actions"]) == 16
            if "leftDeck" in spec:
                assert obs["self"]["deckCount"] == 35 and obs["opponent"]["deckCount"] == 34
            req(path + "/step", {"revision": 0, "slot": -1}, status=400)
            req(path + "/step", {"revision": 0, "slot": 16}, status=400)
            req(path + "/step", {"slot": 0}, status=400)
            assert req(path) == first
            for rev, slot in enumerate(result["decisions"]):
                assert obs["revision"] == rev and not obs["done"]
                assert "hand" not in obs["opponent"] and "seed" not in obs and "log" not in obs
                known = obs["opponent"]["revealedHand"]
                assert all(set(card) == {"position", "id"} and card["id"] and
                           0 <= card["position"] < obs["opponent"]["handCount"] for card in known)
                assert len({c["position"] for c in known}) == len(known)
                known_steps += bool(known)
                assert len(obs["state"]) == obs["stateSize"] == 204 and obs["state"][199] == 0
                assert len(obs["hand"]) <= 9 and len(obs["frontline"]) <= 5
                assert len(obs["self"]["support"]) <= 4 and len(obs["opponent"]["support"]) <= 4
                assert all(act["slot"] == i for i, act in enumerate(obs["actions"]))
                for card in obs["opponent"]["support"] + obs["frontline"]:
                    if card.get("hidden"):
                        assert set(card) == {"position","hidden"}
                for card in obs["self"]["support"] + obs["frontline"]:
                    if not card.get("hidden"):
                        assert card["attacksLeft"] >= 0 and card["movesLeft"] >= 0
                act = obs["actions"][slot]
                types[act["type"]] += 1
                if obs["pendingChoice"]:
                    choices.add(obs["pendingChoice"])
                    assert act["type"] == "ChooseCard"
                reqdata = {"revision":rev,"slot":slot}
                actor = obs["currentSide"]
                obs = req(path + "/step", reqdata)
                assert obs["actor"] == actor and obs["revision"] == rev + 1
                if rev == 0:
                    req(path + "/step", reqdata, status=409)
                    assert len(obs["hand"]) == 5 and obs["currentSide"] == "Right" and len(obs["actions"]) == 32
                if rev == 1:
                    assert len(obs["hand"]) == 4 and obs["clientTurn"] == 1 and not obs["openingMulligan"]
                if not obs["done"]:
                    assert obs["reward"] == 0 and obs["actions"]
            assert obs["done"] and not obs["actions"] and obs["winner"] == result["winner"]
            assert obs["reward"] == (1 if obs["actor"] == obs["winner"] else -1)
            assert not any(obs["diagnostics"].values()), obs["diagnostics"]
            req(path + "/step", {"revision":obs["revision"], "slot":0}, status=409)
            reset = req(path + "/reset", {})
            assert reset["revision"] == obs["revision"] + 1
            assert {**reset, "revision":0} == first
            req(path+"/step", {"revision":0,"slot":0}, status=409)
            assert req(path,method="DELETE")["deleted"] == first["sessionId"]
            req(path, status=404)
            print("OK replay, actions, stale revision, reward, reset, delete", seed, result["winner"], len(result["decisions"]))
        assert set(types) >= {"Mulligan","EndTurn","PlayCard","MoveToFrontline","Attack","ChooseCard"}, types
        assert choices >= {"Forecast","ForecastCard","Scry","Develop","HandTarget","Mobilize"}, choices
        print("OK", dict(types), sorted(choices))
        assert known_steps > 0
        print("observations with visible opponent cards", known_steps)
        print(f"step JSON bytes count={len(sizes)} median={int(median(sizes))} min={min(sizes)} max={max(sizes)}")
        assert req("/ai")["sessions"] == 0
    finally:
        conn.close()
        if proc.poll() is None:
            proc.terminate()
        proc.wait(timeout=10)

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("--exe", type=Path, default=Path(__file__).resolve().parents[1] / "KardsSim/bin/Release/net10.0/KardsSim.dll")
    check(parser.parse_args().exe.resolve())
