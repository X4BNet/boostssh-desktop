import importlib.util
import json
import unittest
from tempfile import TemporaryDirectory
from pathlib import Path

spec = importlib.util.spec_from_file_location("gate",Path(__file__).with_name("coverage.py"))
gate = importlib.util.module_from_spec(spec)
spec.loader.exec_module(gate)


class BranchGate(unittest.TestCase):
    def test_cutoff(self):
        self.assertFalse(gate.passes(0,0))
        self.assertFalse(gate.passes(8999,10000))
        self.assertTrue(gate.passes(9000,10000))

    def test_union(self):
        with TemporaryDirectory() as tmp:
            a, b = Path(tmp)/'a', Path(tmp)/'b'
            def write(path, counter):
                branch = dict(Offset=1,EndOffset=2,Path=0,Ordinal=0,Hits=counter)
                method = dict(Lines={"12":counter},Branches=[branch])
                path.write_text(json.dumps({"prod":{"file":{"class":{"method":method}}}}))
            write(a,0)
            write(b,1)
            branches, lines = gate.collect([a,b],{'prod'})
            self.assertEqual(list(branches.values()),[True])
            self.assertEqual(list(lines.values()),[True])
            with self.assertRaises(ValueError):
                gate.collect([a,a],{'prod'})
            with self.assertRaises(ValueError):
                gate.collect([a],{'prod','missing'})
            b.write_text('{}')
            with self.assertRaises(ValueError):
                gate.collect([a,b],{'prod'})

    def test_cross_platform_inventory(self):
        with TemporaryDirectory() as tmp:
            reports = []
            for name, source, hits in [('windows', r'C:\repo\src\app\Shell.cs', 0),
                                       ('linux', '/user/src/repo/src/app/Shell.cs', 1)]:
                report = Path(tmp) / name
                branch = dict(Offset=1, EndOffset=2, Path=0, Ordinal=0, Hits=hits)
                method = dict(Lines={'8':hits}, Branches=[branch])
                report.write_text(json.dumps({'app':{source:{'Type':{'Run':method}}}}))
                reports.append(report)
            branches, lines = gate.collect(reports, {'app'})
            self.assertEqual(list(branches.values()), [True])
            self.assertEqual(list(lines.values()), [True])
            report.write_text(report.read_text().replace('Shell.cs', 'Other.cs'))
            with self.assertRaisesRegex(ValueError, 'Inconsistent symbols'):
                gate.collect(reports, {'app'})
