"""Aim at the nearest opposing ship and keep one projectile in flight."""
import json
import math
import sys


def choose(state):
    objects = state["battle"]["objects"]
    own = {ship["id"] for ship in state["ships"]}
    targets = [obj["position"] for key, obj in objects.items()
               if obj["type"] == "Ship" and key not in own]
    if not own or not targets or any(obj["type"] == "Projectile" for obj in objects.values()):
        return {"action": "Skip"}

    ship = state["ships"][0]
    x, y = objects[ship["id"]]["position"]
    tx, ty = min(targets, key=lambda p: (p[0] - x)**2 + (p[1] - y)**2)
    course = ship["course"]
    size = course["gridSize"]
    heading = round(math.atan2(ty - y, tx - x) * size / math.tau) % size
    action = "Fire" if course["numerator"] == heading else "Rotate"
    return {"action": action, "objectId": ship["id"], "parameters": {}}


turn = json.load(sys.stdin)
request = turn["request"]
print(json.dumps({"version": 1, "gameId": request["gameId"], "step": request["step"],
                  **choose(turn["state"])}))
