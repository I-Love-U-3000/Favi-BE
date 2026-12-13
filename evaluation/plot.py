"""Render reports solely from finite CSV results; no simulation or labels here."""
import csv
import json
import math
import statistics
from pathlib import Path
import matplotlib
matplotlib.use("Agg")
import matplotlib.pyplot as plt

root = Path(__file__).resolve().parent
def read(name):
    with (root / "results" / (name + ".csv")).open(encoding="utf-8-sig", newline="") as handle:
        rows = list(csv.DictReader(handle))
    assert rows, name
    for row in rows:
        for key, value in row.items():
            if key.endswith(("_mean", "_std")):
                assert math.isfinite(float(value)), (name, key)
    return rows

main = read("main_results")
fig, axes = plt.subplots(1, 2, figsize=(13, 4))
for ax, metric, label in zip(axes, ["precision", "ndcg"], ["Precision@20", "nDCG@20"]):
    ax.bar([r["method"] for r in main], [float(r[metric+"_mean"]) for r in main],
           yerr=[float(r[metric+"_std"]) for r in main], capsize=4)
    ax.set_ylabel(label)
    ax.tick_params(axis="x", rotation=30)
    ax.set_ylim(0, 1)
fig.suptitle("Simulated users: mean +/- sample SD over 3 seeds")
fig.tight_layout()
fig.savefig(root / "results/baseline.png", dpi=160)
plt.close(fig)
sweep = read("sweep_alpha_tau")
alphas = sorted({float(r["alpha"]) for r in sweep})
taus = sorted({float(r["tau"]) for r in sweep})
values = [[next(float(r["precision_mean"]) for r in sweep if float(r["alpha"]) == a and float(r["tau"]) == t) for t in taus] for a in alphas]
fig, ax = plt.subplots(figsize=(6, 4))
im = ax.imshow(values, cmap="viridis")
ax.set_xticks(range(len(taus)), taus)
ax.set_yticks(range(len(alphas)), alphas)
ax.set(xlabel="tau", ylabel="alpha", title="Precision@20 (lambda=0.7)")
for i, row in enumerate(values):
    for j, value in enumerate(row):
        ax.text(j, i, f"{value:.4f}", ha="center", va="center", color="black" if im.norm(value) > .55 else "white")
fig.colorbar(im, ax=ax)
fig.tight_layout()
fig.savefig(root / "results/alpha_tau.png", dpi=160)
plt.close(fig)
rows = sorted(read("sweep_lambda"), key=lambda r: float(r["lambda"]))
fig, ax = plt.subplots(figsize=(6, 4))
for metric in ["precision", "ndcg", "cluster_coverage"]:
    ax.errorbar([float(r["lambda"]) for r in rows], [float(r[metric+"_mean"]) for r in rows],
                yerr=[float(r[metric+"_std"]) for r in rows], marker="o", capsize=4, label=metric)
ax.set(xlabel="MMR lambda", ylabel="Metric", title="alpha=0.2, tau=0.55")
ax.legend()
fig.tight_layout()
fig.savefig(root / "results/lambda.png", dpi=160)
plt.close(fig)
ablation = read("ablation")
def table(rows):
    metrics = ["precision", "ndcg", "category_coverage", "cluster_coverage", "fresh48h", "low_exposure", "fresh_pool_share"]
    text = "| Method | P@20 | nDCG@20 | Category coverage | Cluster coverage | Fresh48h | Low exposure | Fresh pool share |\n|---|---:|---:|---:|---:|---:|---:|---:|\n"
    for r in rows:
        text += "| " + r["method"] + " | " + " | ".join(f"{float(r[m+'_mean']):.4f} ± {float(r[m+'_std']):.4f}" for m in metrics) + " |\n"
    return text
edits = read("edit_compliance")
manifest = json.loads((root / "manifest.json").read_text(encoding="utf-8-sig"))
block = (f"Snapshot: {manifest['snapshot_posts']} bài hợp lệ, {manifest['evaluation_posts']} bài sau loại grid; "
         f"keyword consistency={manifest['keyword_match_rate']:.2%}; clock={manifest['clock']}.\n\n"
         + table(main) + "\ncold_start_oracle: **cận trên: người dùng khai báo đúng chủ đề**.\n\nAblation:\n\n" + table(ablation))
block += "\nEdit compliance (per seed):\n\n| Seed | Valid deletion users | N/A | Reduction % | >=80% | Centroid drift | Weight drift | Locked share before | After |\n|---|---:|---:|---:|---|---:|---:|---:|---:|\n"
for r in edits:
    block += "| " + " | ".join(r.values()) + " |\n"
block += "\nEdit mean ± sample std across three seeds:\n\n"
for metric in ["delete_reduction_percent", "locked_centroid_drift", "locked_weight_drift", "locked_share_before", "locked_share_after"]:
    values = [float(r[metric]) for r in edits if r[metric] != "N/A"]
    block += f"- {metric}: " + (f"{statistics.mean(values):.4f} ± {statistics.stdev(values):.4f}" if len(values) == 3 else "N/A (not all seeds eligible)") + "\n"
block += "\nOnboarding shortage users (mean ± sample std): " + ", ".join(
    f"{r['method']}={float(r['onboarding_shortage_users_mean']):.2f} ± {float(r['onboarding_shortage_users_std']):.2f}" for r in main) + ".\n"
by_method = {r["method"]: r for r in main + ablation}
full = by_method["full"]
block += "\nDiễn giải từ CSV: full P@20=" + f"{float(full['precision_mean']):.4f}" + "; " + "; ".join(
    f"{name}={float(by_method[name]['precision_mean']):.4f}" for name in ["random", "popularity", "cold_start", "cold_start_oracle", "one_centroid"]) + ". "
block += "Các giá trị này không chứng minh full tối ưu precision. Category coverage full / bỏ MMR / bỏ chỗ khám phá: " + " / ".join(
    f"{float(by_method[name]['category_coverage_mean']):.4f}" for name in ["full", "no_mmr", "no_exploration_slots"]) + ".\n"
block += (f"\nQuét alpha × tau: P@20 mean từ {min(float(r['precision_mean']) for r in sweep):.4f} "
          f"đến {max(float(r['precision_mean']) for r in sweep):.4f}; không coi khác biệt nhỏ này là có ý nghĩa thống kê. "
          f"Quét lambda 0.5 → 0.9: P@20 {float(rows[0]['precision_mean']):.4f} → {float(rows[-1]['precision_mean']):.4f}, "
          f"category coverage {float(rows[0]['category_coverage_mean']):.4f} → {float(rows[-1]['category_coverage_mean']):.4f}.\n")
seeds = read("seed_results")
assert {int(r["seed"]) for r in seeds} == {30, 31, 32}
assert len(seeds) == 20 * 3
assert len({(r["family"], r["method"], r["alpha"], r["tau"], r["lambda"], r["seed"]) for r in seeds}) == 60
assert all(0 <= float(r[m]) <= 1 for r in seeds for m in ["precision", "ndcg", "category_coverage", "cluster_coverage", "fresh48h", "low_exposure", "fresh_pool_share"])
path = root / "README.md"
text = path.read_text(encoding="utf-8")
start, end = "<!-- RESULTS START -->", "<!-- RESULTS END -->"
text = text.split(start)[0] + start + "\n\n" + block + "\n" + end + text.split(end)[1]
path.write_text(text, encoding="utf-8")
print("Validated 60 seed rows; rendered three PNGs and README tables")
