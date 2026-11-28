"""Export ContentVec (MIT, lengyue233/content-vec-best) to ONNX: audio [1, N] at 16 kHz -> feats [1, T, 768] (layer 12, 50 fps).
Usage: python export_contentvec.py <model_dir> <out.onnx>"""
import sys

import torch
import torch.nn as nn
from transformers import HubertModel


class HubertModelWithFinalProj(HubertModel):
    def __init__(self, config):
        super().__init__(config)
        self.final_proj = nn.Linear(config.hidden_size, config.classifier_proj_size)


class Layer12(nn.Module):
    def __init__(self, hubert):
        super().__init__()
        self.hubert = hubert

    def forward(self, audio):
        out = self.hubert(audio, output_hidden_states=True)
        # RVC v2 uses layer 12 (768); v1 uses layer 9 through final_proj (256).
        return out["last_hidden_state"], self.hubert.final_proj(out["hidden_states"][9])


model = HubertModelWithFinalProj.from_pretrained(sys.argv[1], use_safetensors=False).eval()
wrapped = Layer12(model).eval()
with torch.no_grad():
    torch.onnx.export(wrapped, (torch.randn(1, 16000),), sys.argv[2], dynamo=False, opset_version=17,
                      input_names=["audio"], output_names=["feats768", "feats256"],
                      dynamic_axes={"audio": {1: "samples"}, "feats768": {1: "frames"}, "feats256": {1: "frames"}})
    print("shapes for 1 s:", [t.shape for t in wrapped(torch.randn(1, 16000))])
