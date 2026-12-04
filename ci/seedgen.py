#!/usr/bin/env python3
# E2E 种子课表生成器：按"作业开始时刻"动态排课。
# 关键设计：在 (现在+10分钟) 处开一条 8 分钟的"空窗"（无课程），写 gap.txt 给截图步骤对表。
# 应用启动 ≈ 作业开始后 5 分钟，落在空窗前 ~5 分钟的一节课里；
# 截图对准空窗前后 —— 岛屿从"满课表"坍缩成"今天没有课程"空态，
# 行数剧变，专测 Bug①（行增删导致玻璃高宽形变/瞬移半高）。
# 空窗外维持 45 分钟连排，保证任何时刻岛上都有内容。
import json, sys, os, datetime

out = sys.argv[1] if len(sys.argv) > 1 else "ci/data/Profiles/Default.json"
gapfile = sys.argv[2] if len(sys.argv) > 2 else "ci/data/gap.txt"
os.makedirs(os.path.dirname(out), exist_ok=True)
os.makedirs(os.path.dirname(gapfile), exist_ok=True)
now = datetime.datetime.now()
gap_start = (now + datetime.timedelta(minutes=10)).hour * 60 + (now + datetime.timedelta(minutes=10)).minute
gap_end = gap_start + 8

subjects = [
    {"Id": f"00000000-0000-0000-0000-0000000010{i:02d}", "Name": n, "Initial": n[0]}
    for i, n in enumerate(["语文", "数学", "英语", "物理", "化学", "生物"])
]

def hm(m):
    return f"{m // 60:02d}:{m % 60:02d}"

items, classes = [], []
ci = 0
m = 0
while m < 24 * 60 - 1:
    end = min(m + 45, 24 * 60)
    if m >= gap_start and m < gap_end:
        m = max(m + 1, gap_end if end > gap_end else m + 1)  # 跳过空窗内起点
        continue
    s, e = m, end
    if s < gap_end and e > gap_start:      # 跨界截断到空窗边
        e = gap_start if s < gap_start else gap_end
    if e - s < 1:
        m += 1
        continue
    items.append({"StartTime": f"{hm(s)}:00",
                  "EndTime": ("23:59:59" if e >= 1440 else f"{hm(e)}:00"), "TimeType": 0})
    classes.append({"Time": f"{hm(s)}:00",
                    "Subjects": [subjects[ci % 6], None, None, None], "IsChanged": False})
    ci += 1
    m = e if e > m else m + 1

layout = {"Name": "E2E", "Layouts": items, "_is_selected": True,
          "Id": "11111111-2222-3333-4444-555555555555"}
plans = {}
for wd in range(7):
    plans[f"00000000-0000-0000-0000-00000000000{wd}"] = {
        "TimeLayout": layout["Id"],
        "TimeRule": {"WeekDay": wd, "WeekCountDiv": 0, "OddEvenWeek": 2},
        "Classes": classes, "IsEnabled": True, "Name": f"CI-{wd}"}

profile = {
    "Id": "00000000-0000-0000-0000-000000009999", "Name": "CI-Profile",
    "Subjects": {s["Id"]: s for s in subjects},
    "TimeLayouts": {layout["Id"]: layout},
    "ClassPlans": plans,
}
json.dump(profile, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=2)
open(gapfile, "w").write(hm(gap_start))
print(f"gap {hm(gap_start)}~{hm(gap_end)} local, lessons={len(items)}, plans=7")
