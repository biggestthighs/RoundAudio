"""Convert an RVC v1/v2 .pth voice model to ONNX for Round Audio.
Usage: python export_rvc.py <in.pth> <out.onnx>   (run with cwd = RVC 2.2.231006 checkout)
Prints a JSON line with the model's sample rate, f0 flag and version."""
import json
import sys

import torch

from infer.lib.infer_pack import models_onnx
from infer.lib.infer_pack.models_onnx import SynthesizerTrnMsNSFsidM


def _flow_forward(self, x, x_mask, g=None, reverse=False):
    # RVC 2.2.231006 modules return (x, logdet) in both directions; its ONNX block forgot to unpack on reverse.
    for flow in (reversed(self.flows) if reverse else self.flows):
        x, _ = flow(x, x_mask, g=g, reverse=reverse)
    return x


models_onnx.ResidualCouplingBlock.forward = _flow_forward


def _synth_forward(self, phone, phone_lengths, pitch, nsff0, g, rnd, skip):
    # Like RVC's realtime skip_head: the encoder and flow see the full context, the expensive decoder only the
    # frames after `skip` (an int64 [1] input), so real-time callers pay only for the audio they keep.
    g = self.emb_g(g.unsqueeze(0)).transpose(1, 2)
    m_p, logs_p, x_mask = self.enc_p(phone, pitch, phone_lengths)
    z_p = (m_p + torch.exp(logs_p) * rnd) * x_mask
    z = self.flow(z_p, x_mask, g=g, reverse=True) * x_mask
    keep = torch.arange(skip.squeeze(), z.size(2))
    return self.dec(torch.index_select(z, 2, keep), torch.index_select(nsff0, 1, keep), g=g)


_original_synth = SynthesizerTrnMsNSFsidM.forward

import math

import torch.nn.functional as F

from infer.lib.infer_pack import attentions

_original_attention = attentions.MultiHeadAttention.attention


def _attention(self, query, key, value, mask=None):
    # Same maths as VITS relative attention, but with gathers instead of pad/reshape tricks that call int(length):
    # the exporter would otherwise freeze the dummy length (200 frames) into the graph.
    b, d, t_s = key.size()
    t_t = query.size(2)
    query = query.view(b, self.n_heads, self.k_channels, t_t).transpose(2, 3)
    key = key.view(b, self.n_heads, self.k_channels, t_s).transpose(2, 3)
    value = value.view(b, self.n_heads, self.k_channels, t_s).transpose(2, 3)
    q = query / math.sqrt(self.k_channels)
    scores = torch.matmul(q, key.transpose(-2, -1))
    w = self.window_size
    if w is not None:
        ar_s, ar_t = torch.arange(t_s), torch.arange(t_t)
        rel = ar_s.unsqueeze(0) - ar_t.unsqueeze(1)  # j - i
        valid = (rel.abs() <= w).to(scores.dtype)
        idx = (rel.clamp(-w, w) + w).unsqueeze(0).unsqueeze(0).expand_as(scores)
        logits = torch.matmul(q, self.emb_rel_k.unsqueeze(0).transpose(-2, -1))  # [b, h, t, 2w+1]
        scores = scores + torch.gather(logits, 3, idx) * valid
    if mask is not None:
        scores = scores.masked_fill(mask == 0, -1e4)
    p_attn = F.softmax(scores, dim=-1)
    output = torch.matmul(p_attn, value)
    if w is not None:
        cols = ar_t.unsqueeze(1) + (torch.arange(2 * w + 1) - w).unsqueeze(0)  # i + r
        inside = (cols >= 0) & (cols <= ar_s.max())
        idx = torch.where(inside, cols, torch.zeros_like(cols))
        idx = idx.unsqueeze(0).unsqueeze(0).expand(b, p_attn.size(1), t_t, 2 * w + 1)
        weights = torch.gather(p_attn, 3, idx) * inside.to(p_attn.dtype)
        output = output + torch.matmul(weights, self.emb_rel_v.unsqueeze(0))
    return output.transpose(2, 3).contiguous().view(b, d, t_t), p_attn

src, dst = sys.argv[1], sys.argv[2]
# weights_only: a .pth is a pickle; never let a downloaded one run code.
cpt = torch.load(src, map_location="cpu", weights_only=True)
version = cpt.get("version", "v1")
cpt["config"][-3] = cpt["weight"]["emb_g.weight"].shape[0]
if not cpt.get("f0", 1):
    sys.exit("This voice model has no pitch input (f0=0); Round Audio needs a pitch model.")
channels = 256 if version == "v1" else 768
net = SynthesizerTrnMsNSFsidM(*cpt["config"], is_half=False, version=version)
net.load_state_dict(cpt["weight"], strict=False)
net.eval()
T = 200
args = (torch.rand(1, T, channels), torch.tensor([T]).long(), torch.randint(5, 255, (1, T)),
        torch.rand(1, T) * 300, torch.LongTensor([0]), torch.rand(1, 192, T), torch.LongTensor([0]))


def _run(a):
    torch.manual_seed(0)
    with torch.no_grad():
        return net(*a)


# Prove the rewritten attention matches the original at two lengths before exporting.
for length in (200, 73):
    a = (args[0][:, :length], torch.tensor([length]).long(), args[2][:, :length], args[3][:, :length], args[4],
         args[5][:, :, :length], args[6])
    attentions.MultiHeadAttention.attention = _original_attention
    SynthesizerTrnMsNSFsidM.forward = _original_synth
    expected = _run(a[:6])
    attentions.MultiHeadAttention.attention = _attention
    SynthesizerTrnMsNSFsidM.forward = _synth_forward
    error = (_run(a) - expected).abs().max().item()
    if error > 1e-3:
        sys.exit(f"Rewritten model differs from RVC's by {error} at {length} frames")
    print(f"rewrite matches original RVC at {length} frames (max diff {error:.2e})", file=sys.stderr)
torch.onnx.export(net, args, dst, dynamo=False, do_constant_folding=False, opset_version=13,
                  input_names=["phone", "phone_lengths", "pitch", "pitchf", "ds", "rnd", "skip"], output_names=["audio"],
                  dynamic_axes={"phone": [1], "pitch": [1], "pitchf": [1], "rnd": [2]})
sr = cpt["config"][-1] if isinstance(cpt["config"][-1], int) else int(str(cpt.get("sr", "40k")).rstrip("k")) * 1000
print(json.dumps({"sampleRate": sr, "version": version, "channels": channels, "info": str(cpt.get("info", ""))}))
