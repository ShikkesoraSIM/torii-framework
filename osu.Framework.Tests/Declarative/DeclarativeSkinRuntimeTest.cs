// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Declarative.Skins;

namespace osu.Framework.Tests.Declarative
{
    [TestFixture]
    public class DeclarativeSkinRuntimeTest
    {
        private string skinDir = null!;

        [SetUp]
        public void SetUp()
        {
            skinDir = Path.Combine(Path.GetTempPath(), "torii-skin-runtime-test", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(skinDir);
        }

        [TearDown]
        public void TearDown()
        {
            try
            {
                Directory.Delete(skinDir, true);
            }
            catch
            {
                // best effort
            }
        }

        private void write(string relativePath, string content)
        {
            string path = Path.Combine(skinDir, relativePath);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, content);
        }

        [Test]
        public void TestCommentedOutPatchesAreIgnored()
        {
            write("patches/Patches.razor", @"
<skin-insert selector=""A::part(x)"" position=""inside-after""><span>kept</span></skin-insert>
<!-- <skin-remove selector=""A::part(y)"" /> -->
@* <skin-insert selector=""A::part(z)""><span>razor-commented</span></skin-insert> *@
");

            using var runtime = new DeclarativeSkinRuntime();
            runtime.LoadOrReloadSkinAsync(skinDir).WaitSafely();

            Assert.That(runtime.CompiledPatches.Select(p => p.RawSelector), Is.EqualTo(new[] { "A::part(x)" }));
        }

        [Test]
        public void TestRemovingLastPatchIsAStructuralChange()
        {
            write("patches/Patches.razor", @"<skin-remove selector=""A::part(y)"" />");

            using var runtime = new DeclarativeSkinRuntime();
            Assert.That(runtime.LoadOrReloadSkinAsync(skinDir).GetResultSafely(), Is.True);
            Assert.That(runtime.LoadOrReloadSkinAsync(skinDir).GetResultSafely(), Is.False, "nothing changed");

            write("patches/Patches.razor", @"<!-- <skin-remove selector=""A::part(y)"" /> -->");
            Assert.That(runtime.LoadOrReloadSkinAsync(skinDir).GetResultSafely(), Is.True, "the patch must be undone");
            Assert.That(runtime.CompiledPatches, Is.Empty);
        }

        [Test]
        public void TestBrokenComponentDoesNotBlockPatchesOrStylesheets()
        {
            write("components/Broken.razor", @"<host override=""Broken"">@ThisDoesNotExist</host>");
            write("patches/Patches.razor", @"<skin-remove selector=""A::part(y)"" />");
            write("styles/theme.css", "A { opacity: 0.5; }");

            using var runtime = new DeclarativeSkinRuntime();
            runtime.LoadOrReloadSkinAsync(skinDir).WaitSafely();

            Assert.That(runtime.LastError, Is.Not.Null.And.Contains("ThisDoesNotExist"));
            Assert.That(runtime.CompiledPatches, Has.Count.EqualTo(1));
            Assert.That(runtime.LoadSkinStylesheets(), Has.Count.EqualTo(1));

            // Editing only the patch file doesn't retry the failing build, but keeps reporting the error.
            write("patches/Patches.razor", @"<skin-remove selector=""A::part(z)"" />");
            runtime.LoadOrReloadSkinAsync(skinDir).WaitSafely();
            Assert.That(runtime.CompiledPatches.Single().RawSelector, Is.EqualTo("A::part(z)"));
            Assert.That(runtime.LastError, Is.Not.Null);
        }
    }
}
