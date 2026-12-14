import importlib.util
from pathlib import Path
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

spec = importlib.util.spec_from_file_location("mamag_identity", Path(__file__).resolve().parents[1] / "verify-product-identity.py")
identity = importlib.util.module_from_spec(spec)
spec.loader.exec_module(identity)


class ProductIdentityTests(unittest.TestCase):
    def setUp(self):
        temporary = TemporaryDirectory()
        self.addCleanup(temporary.cleanup)
        self.root = Path(temporary.name)
        self.project = self.root / "src/Mamag.Runtime/Mamag.Runtime.csproj"
        self.project.parent.mkdir(parents=True)
        (self.root / "Mamag.slnx").write_text(
            '<Solution><Project Path="src/Mamag.Runtime/Mamag.Runtime.csproj" /></Solution>', encoding="utf-8"
        )
        self.project.write_text(
            '<Project><PropertyGroup><PackageId>Mamag.Runtime</PackageId>'
            '<IsPackable>true</IsPackable></PropertyGroup></Project>', encoding="utf-8"
        )
        product = patch.object(identity, "PRODUCTS", {"Mamag.Runtime"})
        product.start()
        self.addCleanup(product.stop)

    def test_candidate_project_identity_is_accepted(self):
        self.assertEqual([], identity.diagnostics(self.root))

    def test_historical_package_reference_is_rejected(self):
        original = self.project.read_text(encoding="utf-8")
        self.project.write_text(original.replace("</Project>",
            '<ItemGroup><PackageReference Include="Penghou.Zhinu" Version="0.2.0-preview.10" />'
            '</ItemGroup></Project>'), encoding="utf-8")
        self.assertTrue(any("legacy product dependency" in error for error in identity.diagnostics(self.root)))

    def test_historical_namespace_is_rejected(self):
        (self.project.parent / "Stale.cs").write_text("namespace Penghou.Zhinu;\n", encoding="utf-8")
        self.assertTrue(any("legacy source namespace" in error for error in identity.diagnostics(self.root)))

    def test_downstream_production_dependency_is_rejected(self):
        original = self.project.read_text(encoding="utf-8")
        self.project.write_text(original.replace("</Project>",
            '<ItemGroup><PackageReference Include="Pilandok.Planning.Durable" Version="0.1.0-preview.7" />'
            '</ItemGroup></Project>'), encoding="utf-8")
        self.assertTrue(any("Pilandok production dependency" in error for error in identity.diagnostics(self.root)))


if __name__ == "__main__":
    unittest.main()
