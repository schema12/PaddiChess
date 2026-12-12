# -*- coding: utf-8 -*-
"""Generate the Colab training notebook (valid ipynb JSON)."""
import json
from pathlib import Path

OUT = Path('F:/dev/jieqi-piece-classifier/notebooks/train_jieqi_piece14_colab.ipynb')

def md(text):
    return {'cell_type': 'markdown', 'metadata': {}, 'source': text.split('\n')}

def code(text):
    return {'cell_type': 'code', 'execution_count': None, 'metadata': {},
            'outputs': [], 'source': text.split('\n')}

cells = []
cells.append(md('''# 14 类揭棋棋子识别 — Colab 训练 Notebook

本 Notebook 用于训练独立的 14 类棋子图像分类器（MobileNetV3-Small）。
**默认不自动开始训练**。请按顺序执行单元格；到「正式训练」单元格才启动优化。

类别：R N B A K C P（红，显示红色字形）/ r n b a k c p（黑，显示黑色字形）。
红车/红马视觉显示为红色「車/馬」，FEN 标签仍为 R/N；颜色是阵营唯一区分。

B012/B015 保留集不在本训练包中。'''))

cells.append(md('## 1. 环境检测'))
cells.append(code('''import sys, torch, torchvision
print('python', sys.version.split()[0])
print('torch', torch.__version__, 'torchvision', torchvision.__version__)
print('cuda available:', torch.cuda.is_available())
if torch.cuda.is_available():
    print('gpu:', torch.cuda.get_device_name(0))'''))

cells.append(md('## 2. 安装依赖'))
cells.append(code('''!pip -q install -r requirements-colab.txt'''))

cells.append(md('## 3. 上传并解压训练包\n运行下面单元格后，选择 `jieqi_piece14_colab_bundle.zip` 上传。'))
cells.append(code('''from google.colab import files
import zipfile, os
uploaded = files.upload()
assert 'jieqi_piece14_colab_bundle.zip' in uploaded, '请上传训练包 ZIP'
with zipfile.ZipFile('jieqi_piece14_colab_bundle.zip') as z:
    z.extractall('piece14')
os.chdir('piece14')
print('解压完成，当前目录:', os.getcwd())'''))

cells.append(md('## 4. 验证类别映射、数量与划分泄漏'))
cells.append(code('''!python scripts/verify_dataset.py'''))

cells.append(md('## 5. 训练曲线可视化工具（可选）'))
cells.append(code('''import matplotlib.pyplot as plt
def plot_history(hist_path='outputs/eval.json'):
    import json
    h = json.load(open(hist_path))['history']
    plt.plot([x['epoch'] for x in h], [x['train_acc'] for x in h], label='train')
    plt.plot([x['epoch'] for x in h], [x['val_acc'] for x in h], label='val')
    plt.xlabel('epoch'); plt.ylabel('accuracy'); plt.legend(); plt.show()
print('ready')'''))

cells.append(md('## 6. 正式训练（请明确执行本单元格后才开始优化）\n- 使用 ImageNet 预训练 MobileNetV3-Small 迁移学习。\n- 数据增强仅作用于 train，且不含翻转/大角度旋转/色相改变（保护红黑颜色与字形）。\n- 按验证集准确率选最佳权重，含 early stopping 与余弦调度。'))
cells.append(code('''!python scripts/train.py --data_dir ./dataset --out_dir ./outputs --epochs 30 --batch 64 --lr 3e-4 --device cuda --pretrained'''))

cells.append(md('## 7. Test 集最终评估与混淆矩阵'))
cells.append(code('''!python scripts/evaluate.py --data_dir ./dataset --out_dir ./outputs
import json
print(json.dumps(json.load(open('outputs/eval_summary.json')), ensure_ascii=False, indent=2))'''))

cells.append(md('## 8. 车马四类混淆专项检查\n查看 confusion_matrix.csv 中 R<->N 与 r<->n 的误分类数量。'))
cells.append(code('''import csv
rows = list(csv.DictReader(open('outputs/confusion_matrix.csv', encoding='utf-8-sig')))
idx = {r['true\\\\pred']: r for r in rows}
for a, b in [('R','N'),('N','R'),('r','n'),('n','r')]:
    print(f'{a}->{b}:', idx[a][b])'''))

cells.append(md('## 9. 导出 ONNX'))
cells.append(code('''!python scripts/export_onnx.py --out_dir ./outputs --onnx ./outputs/jieqi_piece14.onnx'''))

cells.append(md('## 10. ONNX 一致性检查（无外部数据 + PyTorch/ORT 对齐）'))
cells.append(code('''!python scripts/verify_onnx.py --onnx ./outputs/jieqi_piece14.onnx --out_dir ./outputs'''))

cells.append(md('## 11. 打包训练成果下载'))
cells.append(code('''from google.colab import files
import zipfile, os
with zipfile.ZipFile('piece14_results.zip', 'w') as z:
    for root, _, fs in os.walk('outputs'):
        for f in fs:
            z.write(os.path.join(root, f), os.path.relpath(os.path.join(root, f), '.'))
files.download('piece14_results.zip')
print('下载完成: best.pth / jieqi_piece14.onnx / eval.json / CSV 报告')'''))

nb = {'cells': cells, 'metadata': {
    'kernelspec': {'display_name': 'Python 3', 'language': 'python', 'name': 'python3'},
    'language_info': {'name': 'python', 'version': '3.10'},
    'colab': {'name': 'train_jieqi_piece14_colab.ipynb'}},
    'nbformat': 4, 'nbformat_minor': 5}
OUT.write_text(json.dumps(nb, ensure_ascii=False, indent=1), encoding='utf-8')
print('wrote', OUT, 'cells', len(cells))
