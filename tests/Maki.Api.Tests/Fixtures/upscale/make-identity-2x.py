"""
Writes identity-2x.onnx: a nearest-neighbour 2x upsample that stands in for a real upscale model in
tests. Input "input" float32 [1,3,H,W] with dynamic H and W, output "output" [1,3,2H,2W].

Also writes identity-2x-fp16.onnx (float16 tensors), identity-4x.onnx (nearest 4x), and
identity-2x-crop12.onnx and identity-2x-crop16.onnx (output already cropped, as the bundled Maki 2x is).

Needs the onnx package: python make-identity-2x.py
"""

from pathlib import Path

import numpy as np
import onnx
from onnx import TensorProto, helper, numpy_helper

here = Path(__file__).resolve().parent

scales = numpy_helper.from_array(np.array([1, 1, 2, 2], dtype=np.float32), name="scales")
resize = helper.make_node(
    "Resize",
    inputs=["input", "", "scales"],
    outputs=["output"],
    mode="nearest",
    coordinate_transformation_mode="asymmetric",
    nearest_mode="floor",
)
graph = helper.make_graph(
    [resize],
    "identity_2x",
    [helper.make_tensor_value_info("input", TensorProto.FLOAT, [1, 3, "height", "width"])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT, [1, 3, "out_height", "out_width"])],
    initializer=[scales],
)
model = helper.make_model(graph, opset_imports=[helper.make_opsetid("", 13)], ir_version=8)
onnx.checker.check_model(model)
onnx.save(model, str(here / "identity-2x.onnx"))
print("wrote", here / "identity-2x.onnx")

# The same upsample with float16 input and output, the way SPAN-S takes its tensors.
to_float = helper.make_node("Cast", inputs=["input"], outputs=["input32"], to=TensorProto.FLOAT)
resize32 = helper.make_node(
    "Resize",
    inputs=["input32", "", "scales"],
    outputs=["output32"],
    mode="nearest",
    coordinate_transformation_mode="asymmetric",
    nearest_mode="floor",
)
to_half = helper.make_node("Cast", inputs=["output32"], outputs=["output"], to=TensorProto.FLOAT16)
graph16 = helper.make_graph(
    [to_float, resize32, to_half],
    "identity_2x_fp16",
    [helper.make_tensor_value_info("input", TensorProto.FLOAT16, [1, 3, "height", "width"])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT16, [1, 3, "out_height", "out_width"])],
    initializer=[scales],
)
model16 = helper.make_model(graph16, opset_imports=[helper.make_opsetid("", 13)], ir_version=8)
onnx.checker.check_model(model16)
onnx.save(model16, str(here / "identity-2x-fp16.onnx"))
print("wrote", here / "identity-2x-fp16.onnx")

# A nearest-neighbour 4x, standing in for Real-ESRGAN's 4x-then-halve adapter.
scales4 = numpy_helper.from_array(np.array([1, 1, 4, 4], dtype=np.float32), name="scales")
resize4 = helper.make_node(
    "Resize",
    inputs=["input", "", "scales"],
    outputs=["output"],
    mode="nearest",
    coordinate_transformation_mode="asymmetric",
    nearest_mode="floor",
)
graph4 = helper.make_graph(
    [resize4],
    "identity_4x",
    [helper.make_tensor_value_info("input", TensorProto.FLOAT, [1, 3, "height", "width"])],
    [helper.make_tensor_value_info("output", TensorProto.FLOAT, [1, 3, "out_height", "out_width"])],
    initializer=[scales4],
)
model4 = helper.make_model(graph4, opset_imports=[helper.make_opsetid("", 13)], ir_version=8)
onnx.checker.check_model(model4)
onnx.save(model4, str(here / "identity-4x.onnx"))
print("wrote", here / "identity-4x.onnx")

# The 2x upsample with its output cropped by `crop` source px per side, recorded the way the bundled
# Maki 2x records it. 16 is more than the 12 px tile pad and must fail at load.
for crop in (12, 16):
    cut = 2 * crop
    graph_crop = helper.make_graph(
        [
            helper.make_node(
                "Resize",
                inputs=["input", "", "scales"],
                outputs=["full"],
                mode="nearest",
                coordinate_transformation_mode="asymmetric",
                nearest_mode="floor",
            ),
            helper.make_node("Slice", ["full", "starts", "ends", "axes"], ["output"]),
        ],
        f"identity_2x_crop{crop}",
        [helper.make_tensor_value_info("input", TensorProto.FLOAT, [1, 3, "height", "width"])],
        [helper.make_tensor_value_info("output", TensorProto.FLOAT, [1, 3, "out_height", "out_width"])],
        initializer=[
            scales,
            numpy_helper.from_array(np.array([cut, cut], dtype=np.int64), name="starts"),
            numpy_helper.from_array(np.array([-cut, -cut], dtype=np.int64), name="ends"),
            numpy_helper.from_array(np.array([2, 3], dtype=np.int64), name="axes"),
        ],
    )
    model_crop = helper.make_model(graph_crop, opset_imports=[helper.make_opsetid("", 13)], ir_version=8)
    helper.set_model_props(model_crop, {"maki.context_crop": str(crop)})
    onnx.checker.check_model(model_crop)
    onnx.save(model_crop, str(here / f"identity-2x-crop{crop}.onnx"))
    print("wrote", here / f"identity-2x-crop{crop}.onnx")

# The 2x upsample cropped by 8 px a side with its input named "x", standing in for waifu2x ArtScan N2, whose
# release copy records its own 8 px crop this way.
graph_x = helper.make_graph(
    [
        helper.make_node(
            "Resize",
            inputs=["x", "", "scales"],
            outputs=["full"],
            mode="nearest",
            coordinate_transformation_mode="asymmetric",
            nearest_mode="floor",
        ),
        helper.make_node("Slice", ["full", "starts", "ends", "axes"], ["y"]),
    ],
    "identity_2x_crop8_x",
    [helper.make_tensor_value_info("x", TensorProto.FLOAT, [1, 3, "height", "width"])],
    [helper.make_tensor_value_info("y", TensorProto.FLOAT, [1, 3, "out_height", "out_width"])],
    initializer=[
        scales,
        numpy_helper.from_array(np.array([16, 16], dtype=np.int64), name="starts"),
        numpy_helper.from_array(np.array([-16, -16], dtype=np.int64), name="ends"),
        numpy_helper.from_array(np.array([2, 3], dtype=np.int64), name="axes"),
    ],
)
model_x = helper.make_model(graph_x, opset_imports=[helper.make_opsetid("", 13)], ir_version=8)
helper.set_model_props(model_x, {"maki.context_crop": "8"})
onnx.checker.check_model(model_x)
onnx.save(model_x, str(here / "identity-2x-crop8-x.onnx"))
print("wrote", here / "identity-2x-crop8-x.onnx")
