using System.Text;
using PCSearch.Core.Utilities;

namespace PCSearch.Core.Tests;

public sealed class PathNormalizerTests
{
    [Fact]
    public void NormalizeSearchTextIsUnicodeAndCaseStable()
    {
        string composed = "Ｆｉｒｅｂａｓｅ".Normalize(NormalizationForm.FormKC);
        Assert.Equal("FIREBASE", PathNormalizer.NormalizeSearchText(composed));
        Assert.Equal("فاتورة الكهرباء", PathNormalizer.NormalizeSearchText("  فاتورة الكهرباء  "));
    }

    [Fact]
    public void IsSameOrDescendantRequiresAPathBoundary()
    {
        string parent = Path.Combine(Path.GetTempPath(), "PCSearch", "Test");
        string child = Path.Combine(parent, "Nested", "file.txt");
        string siblingWithSamePrefix = parent + "2";

        Assert.True(PathNormalizer.IsSameOrDescendant(parent, parent));
        Assert.True(PathNormalizer.IsSameOrDescendant(child, parent));
        Assert.False(PathNormalizer.IsSameOrDescendant(siblingWithSamePrefix, parent));
    }
}
