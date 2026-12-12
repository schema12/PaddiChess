# -*- coding: utf-8 -*-
"""Train 14-class MobileNetV3-Small classifier (Colab / local CPU smoke only).

Usage:
  python train.py --data_dir ./dataset --out_dir ./outputs --epochs 30 \
      --device cuda --pretrained
This script NEVER runs on import. Formal training is executed explicitly by the user.
"""
import argparse, csv, json, os, random, shutil, time, copy
from pathlib import Path
import numpy as np
import torch
import torch.nn as nn
from torch.utils.data import DataLoader
from torchvision import datasets, transforms, models


def build_transforms(augment=True):
    norm = transforms.Normalize(mean=[0.5, 0.5, 0.5], std=[0.5, 0.5, 0.5])
    if augment:
        train_tf = transforms.Compose([
            transforms.Resize((80, 80)),
            transforms.RandomResizedCrop(64, scale=(0.88, 1.0), ratio=(0.92, 1.08)),
            transforms.RandomRotation(4),                 # small rotation only
            transforms.ColorJitter(brightness=0.12, contrast=0.12),  # NO hue/saturation flip
            transforms.GaussianBlur(3, sigma=(0.1, 0.6)),
            transforms.ToTensor(),
            norm,
        ])
    else:
        train_tf = transforms.Compose([
            transforms.Resize((64, 64)), transforms.ToTensor(), norm,
        ])
    eval_tf = transforms.Compose([
        transforms.Resize((64, 64)), transforms.ToTensor(), norm,
    ])
    return train_tf, eval_tf


def make_model(n_classes, pretrained):
    weights = models.MobileNet_V3_Small_Weights.IMAGENET1K_V1 if pretrained else None
    net = models.mobilenet_v3_small(weights=weights)
    in_f = net.classifier[-1].in_features
    net.classifier[-1] = nn.Linear(in_f, n_classes)
    return net


def make_dataset(root, tf, classes, cdir):
    """ImageFolder with targets remapped so that label i always means classes[i] (class_map.json)."""
    ds = datasets.ImageFolder(str(root), transform=tf)
    dir_to_cls = {v: k for k, v in cdir.items()}
    assert set(ds.classes) == set(dir_to_cls), f'class dirs mismatch in {root}: {ds.classes}'
    # ImageFolder indexes class dirs alphabetically (black_a=0 ... red_R=13); remap to class_map order.
    remap = {ds.class_to_idx[d]: classes.index(dir_to_cls[d]) for d in ds.classes}
    ds.samples = [(p, remap[t]) for p, t in ds.samples]
    ds.targets = [t for _, t in ds.samples]
    ds.classes = [cdir[c] for c in classes]
    ds.class_to_idx = {d: i for i, d in enumerate(ds.classes)}
    assert all(Path(p).parent.name == ds.classes[t] for p, t in ds.samples), str(root)
    return ds


def predict_probs(model, loader, device):
    """One ordered pass: softmax probabilities, labels, source paths."""
    model.eval()
    probs, ys = [], []
    with torch.no_grad():
        for x, y in loader:
            probs.append(torch.softmax(model(x.to(device)), 1).cpu().numpy())
            ys.append(y.numpy())
    return np.concatenate(probs), np.concatenate(ys), [p for p, _ in loader.dataset.samples]


def run_epoch(model, loader, criterion, optimizer, device, train=True):
    model.train(train)
    total_loss, correct, n = 0.0, 0, 0
    all_p, all_y = [], []
    with torch.set_grad_enabled(train):
        for x, y in loader:
            x, y = x.to(device), y.to(device)
            out = model(x)
            loss = criterion(out, y)
            if train:
                optimizer.zero_grad(); loss.backward(); optimizer.step()
            total_loss += loss.item() * y.size(0)
            pred = out.argmax(1)
            correct += (pred == y).sum().item()
            n += y.size(0)
            all_p.append(pred.cpu().numpy()); all_y.append(y.cpu().numpy())
    return total_loss / n, correct / n, np.concatenate(all_y), np.concatenate(all_p)


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument('--data_dir', default='./dataset')
    ap.add_argument('--out_dir', default='./outputs')
    ap.add_argument('--epochs', type=int, default=30)
    ap.add_argument('--batch', type=int, default=32)
    ap.add_argument('--lr', type=float, default=3e-4)
    ap.add_argument('--device', default='cpu')
    ap.add_argument('--pretrained', action='store_true')
    ap.add_argument('--patience', type=int, default=8)
    ap.add_argument('--seed', type=int, default=0)
    ap.add_argument('--resume', default='')
    ap.add_argument('--mirror_dir', default='')
    args = ap.parse_args()
    from sklearn.metrics import f1_score
    torch.manual_seed(args.seed); np.random.seed(args.seed); random.seed(args.seed)

    root = Path(__file__).resolve().parent.parent
    cmap = json.load(open(root / 'class_map.json', encoding='utf-8'))
    cfg = json.load(open(root / 'dataset_config.json', encoding='utf-8'))
    classes = cmap['classes']
    cdir = cmap['class_to_dir']
    data = Path(args.data_dir)
    if not data.is_absolute():
        data = root / data
    out = Path(args.out_dir)
    if not out.is_absolute():
        out = root / out
    out.mkdir(parents=True, exist_ok=True)

    tr_tf, ev_tf = build_transforms(augment=True)
    dsets = {}
    for sp, tf in (('train', tr_tf), ('val', ev_tf), ('test', ev_tf)):
        dsets[sp] = make_dataset(data / sp, tf, classes, cdir)
        assert dsets[sp].classes == sorted(cdir[c] for c in classes) or set(dsets[sp].classes) == set(cdir.values()), \
            f'class dirs mismatch in {sp}: {dsets[sp].classes}'
    loaders = {sp: DataLoader(dsets[sp], batch_size=args.batch, shuffle=(sp == 'train'),
                              num_workers=2, pin_memory=True) for sp in dsets}

    # guard: per-class label counts must equal dataset_config.json (also proves label order)
    for sp, ds in dsets.items():
        got = [sum(1 for _, t in ds.samples if t == i) for i in range(len(classes))]
        want = [cfg['split_counts'][sp][c] for c in classes]
        print(sp, 'per-class', dict(zip(classes, got)), flush=True)
        assert got == want, f'{sp} label counts differ from dataset_config.json: {got} vs {want}'

    device = torch.device(args.device if torch.cuda.is_available() or args.device == 'cpu' else 'cpu')
    model = make_model(len(classes), args.pretrained).to(device)
    n_params = sum(p.numel() for p in model.parameters())
    print(f'device={device} params={n_params:,} classes={len(classes)}')

    # class weights from train counts
    cnt = [cfg['split_counts']['train'][c] for c in classes]
    inv = 1.0 / np.array(cnt, dtype=np.float64)
    w = torch.tensor(inv / inv.mean(), dtype=torch.float32, device=device)
    criterion = nn.CrossEntropyLoss(weight=w, label_smoothing=0.02)
    optimizer = torch.optim.AdamW(model.parameters(), lr=args.lr, weight_decay=1e-4)
    sched = torch.optim.lr_scheduler.CosineAnnealingLR(optimizer, T_max=args.epochs)

    best_acc, best_state, bad, best_ep = -1.0, None, 0, 0
    history, start_ep = [], 0
    if args.resume:
        ck = torch.load(args.resume, map_location='cpu', weights_only=False)
        if ck.get('finished') and (out / 'eval.json').exists():
            print(f'checkpoint {args.resume} is finished and evaluated; nothing to do', flush=True)
            return
        model.load_state_dict(ck['model'])
        optimizer.load_state_dict(ck['optimizer'])
        sched.load_state_dict(ck['scheduler'])
        start_ep, best_acc, best_ep, bad, history = ck['epoch'], ck['best_acc'], ck['best_epoch'], ck['bad'], ck['history']
        random.setstate(ck['rng']['py']); np.random.set_state(ck['rng']['np'])
        torch.set_rng_state(ck['rng']['torch_cpu'])
        if torch.cuda.is_available() and ck['rng'].get('torch_cuda') is not None:
            torch.cuda.set_rng_state_all(ck['rng']['torch_cuda'])
        if ck.get('finished'):
            start_ep = args.epochs      # training was complete; only the final test pass is missing
        print(f'resumed from {args.resume}: next epoch {start_ep + 1}, best_epoch {best_ep}, best_val_acc {best_acc:.4f}', flush=True)

    def mirror(*names):
        if not args.mirror_dir:
            return
        try:
            os.makedirs(args.mirror_dir, exist_ok=True)
            for n in names:
                shutil.copy2(out / n, Path(args.mirror_dir) / n)
        except OSError as e:
            print(f'WARNING mirror to {args.mirror_dir} failed: {e}', flush=True)

    def save_ckpt(epoch, finished):
        ck = {'epoch': epoch, 'model': model.state_dict(), 'optimizer': optimizer.state_dict(),
              'scheduler': sched.state_dict(), 'best_acc': best_acc, 'best_epoch': best_ep, 'bad': bad,
              'history': history, 'classes': classes, 'args': vars(args), 'finished': finished,
              'rng': {'py': random.getstate(), 'np': np.random.get_state(),
                      'torch_cpu': torch.get_rng_state(),
                      'torch_cuda': torch.cuda.get_rng_state_all() if torch.cuda.is_available() else None}}
        last, prev, tmp = out / 'ckpt_last.pt', out / 'ckpt_prev.pt', out / 'ckpt_last.pt.tmp'
        torch.save(ck, tmp)
        if last.exists():
            os.replace(last, prev)
        os.replace(tmp, last)

    for ep in range(start_ep, args.epochs):
        t0 = time.time(); lr_now = optimizer.param_groups[0]['lr']
        tl, tr_acc, _, _ = run_epoch(model, loaders['train'], criterion, optimizer, device, True)
        vl, va, vy, vp = run_epoch(model, loaders['val'], criterion, optimizer, device, False)
        sched.step()
        vf1 = float(f1_score(vy, vp, labels=range(len(classes)), average='macro', zero_division=0))
        history.append({'epoch': ep + 1, 'train_loss': tl, 'train_acc': tr_acc, 'val_loss': vl,
                        'val_acc': va, 'val_macro_f1': vf1, 'lr': lr_now,
                        'epoch_seconds': round(time.time() - t0, 2)})
        print(f"ep{ep+1:02d} train_loss={tl:.4f} train_acc={tr_acc:.4f} val_loss={vl:.4f} "
              f"val_acc={va:.4f} val_macroF1={vf1:.4f} {time.time()-t0:.1f}s", flush=True)
        if va > best_acc:                      # model selection: val accuracy only
            best_acc, bad, best_ep = va, 0, ep + 1
            best_state = copy.deepcopy(model.state_dict())
            torch.save(best_state, out / 'best.pth')
        else:
            bad += 1
        save_ckpt(ep + 1, finished=(bad >= args.patience) or (ep + 1 == args.epochs))
        with open(out / 'metrics.csv', 'w', newline='', encoding='utf-8') as fh:
            w = csv.DictWriter(fh, fieldnames=list(history[0].keys())); w.writeheader(); w.writerows(history)
        json.dump(history, open(out / 'history.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
        mirror('ckpt_last.pt', 'best.pth', 'metrics.csv', 'history.json')
        if bad >= args.patience:
            print('early stop', flush=True); break
    if best_state is None:                     # resumed run: best weights live in best.pth
        best_state = torch.load(out / 'best.pth', map_location='cpu')
    torch.save(model.state_dict(), out / 'last.pth')   # final (last trained epoch) weights
    model.load_state_dict(best_state)                  # fixed by val before test is touched

    # test evaluation: exactly one pass, after the model has been fixed by val
    tprob, ty, tpaths = predict_probs(model, loaders['test'], device)
    tpred = tprob.argmax(1); ta = float((tpred == ty).mean())
    np.savez(out / 'test_probs.npz', probs=tprob, labels=ty, preds=tpred,
             paths=np.array([str(Path(p).relative_to(data)) for p in tpaths]), classes=np.array(classes))
    from sklearn.metrics import confusion_matrix, classification_report
    cm = confusion_matrix(ty, tpred, labels=range(len(classes)))
    cls_report = classification_report(ty, tpred, labels=range(len(classes)),
                                       target_names=classes, output_dict=True, zero_division=0)
    json.dump({'test_acc': ta, 'confusion_matrix': cm.tolist(), 'report': cls_report,
               'history': history, 'params': n_params, 'classes': classes,
               'label_order': 'class_map.json order (ImageFolder alphabetical order remapped)',
               'best_epoch': best_ep, 'epochs_run': len(history), 'best_val_acc': best_acc,
               'train_seconds': round(sum(h['epoch_seconds'] for h in history), 2),
               'args': vars(args), 'seed': args.seed},
              open(out / 'eval.json', 'w', encoding='utf-8'), ensure_ascii=False, indent=2)
    mirror('last.pth', 'eval.json', 'test_probs.npz')
    print(f'TEST acc={ta:.4f} best_epoch={best_ep} best_val_acc={best_acc:.4f} epochs={len(history)}', flush=True)
    print('saved', out / 'best.pth', out / 'last.pth', out / 'eval.json', flush=True)


if __name__ == '__main__':
    main()
