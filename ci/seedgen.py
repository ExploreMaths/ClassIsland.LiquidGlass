#!/usr/bin/env python3
# E2E 种子课表生成器：按"作业开始时刻"动态排课。
# 关键设计：在 (现在+10分钟) 处开一条 8 分钟的"空窗"（无课程），写 gap.txt 给截图步骤对表。
# 应用启动 ≈ 作业开始后 5 分钟，落在空窗前 ~5 分钟的一节课里；
# 截图对准空窗前后 —— 岛屿从"满课表"坍缩成"今天没有课程"空态，
# 行数剧变，专测 Bug①（行增删导致玻璃高宽形变/瞬移半高）。
# 空窗外维持 45 分钟连排，保证任何时刻岛上都有内容。
#
# 注意：profile schema 必须与 ci-seed/Default.json 完全一致（ClassIsland 按
# Dictionary<Guid,…> 反序列化，字段名错了静默回退默认值、不报错）：
#   Subject    {"Name","Initial"}                    （Id 是字典键）
#   TimeLayout {"Name","Layouts"}                     （Id 是字典键；Layouts 内 StartTime/EndTime/TimeType）
#   ClassPlan  {"Name","TimeLayoutId","TimeRule","Classes"}
#   Class      {"Index","SubjectId","IsEnabled"}
#   TimeRule   {"WeekDay","WeekCountDiv":0,"WeekCountDivTotal":2}
import json, sys, os, datetime

out = sys.argv[1] if len(sys.argv) > 1 else "ci/data/Profiles/Default.json"
gapfile = sys.argv[2] if len(sys.argv) > 2 else "ci/data/gap.txt"
os.makedirs(os.path.dirname(out), exist_ok=True)
os.makedirs(os.path.dirname(gapfile), exist_ok=True)
now = datetime.datetime.now()
gap_start = (now + datetime.timedelta(minutes=10)).hour * 60 + (now + datetime.timedelta(minutes=10)).minute
gap_end = 24 * 60   # 空窗一直开到当天结束：空窗一过 = 「今天没有课程」，岛屿必然坍缩

names = ["语文", "数学", "英语", "物理", "化学", "生物"]
subjects = {f"00000000-0000-0000-0000-0000000010{i:02d}": {"Name": n, "Initial": n}
            for i, n in enumerate(names)}

def hm(m):
    return f"{m // 60:02d}:{m % 60:02d}"

items, class_index = [], []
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
    class_index.append({"Index": len(items) - 1,
                        "SubjectId": f"00000000-0000-0000-0000-0000000010{ci % 6:02d}",
                        "IsEnabled": True})
    ci += 1
    m = e if e > m else m + 1

layout_id = "11111111-2222-3333-4444-555555555555"
plans = {}
for wd in range(7):
    plans[f"00000000-0000-0000-0000-00000000000{wd}"] = {
        "Name": f"CI-{wd}",
        "TimeLayoutId": layout_id,
        "TimeRule": {"WeekDay": wd, "WeekCountDiv": 0, "WeekCountDivTotal": 2},
        "Classes": class_index}

profile = {
    "Id": "00000000-0000-0000-0000-000000009999", "Name": "CI-Profile",
    "Subjects": subjects,
    "TimeLayouts": {layout_id: {"Name": "E2E", "Layouts": items}},
    "ClassPlans": plans,
}
json.dump(profile, open(out, "w", encoding="utf-8"), ensure_ascii=False, indent=1)
open(gapfile, "w").write(hm(gap_start))
print(f"gap {hm(gap_start)}~{hm(gap_end)} local, lessons={len(items)}, plans=7")
