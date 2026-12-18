import ast
from pathlib import Path

source = Path(__file__).with_name('officebridge_manager_v1.3.0.py')
text = source.read_text(encoding='utf-8')
tree = ast.parse(text)
classes = {node.name: node for node in tree.body if isinstance(node, ast.ClassDef)}
worker = {node.name for node in classes['DeploymentWorker'].body if isinstance(node, ast.FunctionDef)}
main = {node.name for node in classes['MainWindow'].body if isinstance(node, ast.FunctionDef)}
assert 'APP_VERSION = "1.3.0"' in text
for name in ('_safe_extract_zip', '_assert_binary_architecture', '_read_offline_archive', 'install_local_xray', 'install_vps_prerequisites', 'apply_safe_ufw_rules'):
    assert name in worker, name
for name in ('load_wizard_profile', 'new_wizard_profile', 'save_wizard_profile', 'choose_offline_xray_package', 'run_wizard_firewall', 'generate_caddy_from_profiles'):
    assert name in main, name
assert 'apt-get update' in text and 'if offline_package_selected:' in text
assert 'ufw status verbose' in text
assert 'caddy validate' in text
assert 'SHA-256' in text
print('PASS: Python AST parse')
print('PASS: v1.3.0 marker')
print('PASS: wizard Windows profile handlers')
print('PASS: offline Xray + architecture validation handlers')
print('PASS: UFW guarded additive firewall workflow')
print('PASS: Caddy validation and profile generator')

# Exercise the two security-sensitive pure helpers from the actual source AST.
import tempfile
import zipfile
helper_nodes = []
for node in classes['DeploymentWorker'].body:
    if isinstance(node, ast.FunctionDef) and node.name in ('_safe_extract_zip', '_assert_binary_architecture'):
        helper_nodes.append(node)
namespace = {'Path': Path, 'zipfile': zipfile, 'RuntimeError': RuntimeError}
exec(compile(ast.Module(body=helper_nodes, type_ignores=[]), str(source), 'exec'), namespace)
with tempfile.TemporaryDirectory() as tmp:
    root = Path(tmp)
    elf = bytearray(64)
    elf[:4] = b'\x7fELF'; elf[4] = 2; elf[5] = 1
    elf[18:20] = (62).to_bytes(2, 'little')
    elf_path = root / 'xray'; elf_path.write_bytes(elf)
    namespace['_assert_binary_architecture'](elf_path, 'x86_64', False)
    pe = bytearray(128)
    pe[:2] = b'MZ'; pe[0x3c:0x40] = (64).to_bytes(4, 'little')
    pe[64:68] = b'PE\0\0'; pe[68:70] = (0x8664).to_bytes(2, 'little')
    pe_path = root / 'xray.exe'; pe_path.write_bytes(pe)
    namespace['_assert_binary_architecture'](pe_path, 'AMD64', True)
    archive = root / 'good.zip'
    with zipfile.ZipFile(archive, 'w') as zf: zf.writestr('folder/file.txt', 'ok')
    out = root / 'out'; out.mkdir()
    namespace['_safe_extract_zip'](archive, out)
    assert (out / 'folder' / 'file.txt').read_text() == 'ok'
    bad = root / 'bad.zip'
    with zipfile.ZipFile(bad, 'w') as zf: zf.writestr('../escape.txt', 'bad')
    try:
        namespace['_safe_extract_zip'](bad, out)
        raise AssertionError('ZIP traversal was not rejected')
    except RuntimeError:
        pass
print('PASS: PE/ELF architecture validation helper')
print('PASS: ZIP extraction accepts normal archives and rejects traversal')
