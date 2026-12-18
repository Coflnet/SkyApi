"""Join raw Loki messages into one JSON record per confirmed, fully priced purchase.

logcli query --output=raw --since=1h --limit=50000 \
  '{service_name=~"sky-api|sky-player-state|sky-commands-mod"} |~ "^Lowball(Recommendation|Purchase|Feedback) "' \
  | python3 tools/lowball-report.py
"""

import json
import sys


def report(lines):
    quotes, purchases, feedback = {}, {}, {}
    for line in lines:
        event, snapshot, value = line.strip().split(" ", 2)
        if event == "LowballFeedback":
            feedback[snapshot] = value
            continue
        total, payload = value.split(" ", 1)
        if event == "LowballRecommendation":
            quotes[snapshot] = int(total), json.loads(payload)
        elif event == "LowballPurchase":
            items, end = json.JSONDecoder().raw_decode(payload)
            purchases[snapshot] = int(total), items, json.loads(payload[end:])

    for snapshot, (paid, items, offers) in purchases.items():
        if snapshot not in quotes:
            continue
        recommended, estimates = quotes[snapshot]
        # A partial quote cannot price the whole purchase. A bundle has only one known price.
        if items != [{k: est[k] for k in ("Slot", "Tag", "Count")} for est in estimates]:
            continue
        yield dict(Snapshot=snapshot, RecommendedCoins=recommended, PaidCoins=paid,
                   DeltaCoins=paid - recommended, Items=estimates, Offers=offers,
                   Reason=feedback.get(snapshot))


if __name__ == "__main__":
    for trade in report(sys.stdin):
        print(json.dumps(trade))
