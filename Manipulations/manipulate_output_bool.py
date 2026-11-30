import argparse
from pathlib import Path
import re

parser = argparse.ArgumentParser(description="Generate Boolean output assignment negations.")
parser.add_argument("--scene", default="AssemblerAnalog")
scene = parser.parse_args().scene
script_dir = Path(__file__).resolve().parent
output_dir = script_dir / scene

# Load source lines
with open(script_dir.parent / "Scenes" / f"{scene}.cs", "r") as f:
    lines = f.readlines()

# 1: Find all output boolean variables
bool_output_pattern = re.compile(
    r'MemoryBit\s+(\w+)\s*=\s*MemoryMap\.Instance\.GetBit\(".*?",\s*MemoryType\.Output\);'
)
bool_outputs = set()
for line in lines:
    match = bool_output_pattern.search(line)
    if match:
        bool_outputs.add(match.group(1))
print(f"Boolean outputs: {sorted(bool_outputs)}")

# 2: Locate Execute() bounds
execute_start = None
brace_depth = 0
for i, line in enumerate(lines):
    if "public override void Execute" in line:
        execute_start = i
        break
else:
    raise RuntimeError("Execute() method not found")
for i in range(execute_start, len(lines)):
    brace_depth += lines[i].count("{") - lines[i].count("}")
    if brace_depth == 0 and i > execute_start:
        execute_end = i
        break

# 3: Find boolean assignments inside Execute()
bool_assign_pattern = re.compile(r"(\s*)(\w+)\.Value\s*=\s*(.+?);")
bool_assign_lines = []  # (line_idx, indent, var_name, original_rhs, assignment_targets)
for i in range(execute_start, execute_end + 1):
    match = bool_assign_pattern.match(lines[i])
    if match:
        indent, var, rhs = match.groups()
        if var in bool_outputs:
            targets = [var]
            rhs = rhs.strip()
            # A chained assignment writes several actuators. Generate one variant per
            # target, preserving the other targets and evaluating the original RHS once.
            while (chained := re.match(r"(\w+)\.Value\s*=\s*(?!=)(.+)", rhs)):
                target, rhs = chained.groups()
                if target not in bool_outputs:
                    raise ValueError(f"Unsupported non-Boolean output in chain at line {i+1}: {target}")
                targets.append(target)
            for target in dict.fromkeys(targets):
                bool_assign_lines.append((i, indent, target, rhs.strip(), targets))

# 4: Generate negated variants
output_dir.mkdir(exist_ok=True)
for line_idx, indent, var, rhs, targets in bool_assign_lines:
    new_lines = lines.copy()
    neg_rhs = f"!({rhs})"
    if len(targets) == 1:
        new_lines[line_idx] = f"{indent}{var}.Value = {neg_rhs};\n"
    else:
        temporary = f"__manipulatedOutputRhsL{line_idx+1}"
        statements = [f"{indent}{{", f"{indent}    bool {temporary} = {rhs};"]
        for target in reversed(targets):
            value = f"!{temporary}" if target == var else temporary
            statements.append(f"{indent}    {target}.Value = {value};")
        statements.append(f"{indent}}}")
        new_lines[line_idx] = "\n".join(statements) + "\n"

    new_class_name = f"{scene}_{var}_L{line_idx+1}"
    for i, line in enumerate(new_lines):
        if f"class {scene}" in line:
            new_lines[i] = line.replace(scene, new_class_name)
        elif f"{scene}(" in line:
            new_lines[i] = line.replace(f"{scene}(", f"{new_class_name}(")

    with open(output_dir / f"{new_class_name}.cs", "w") as f:
        f.writelines(new_lines)

print(f"Generated {len(bool_assign_lines)} boolean output manipulation variants in {output_dir}")
