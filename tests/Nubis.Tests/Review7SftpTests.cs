using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Nubis;
using Xunit;

namespace Nubis.Tests;

/// <summary>7차 검수 — SFTP 패널: 큰 목록 선택 복원 (SftpListBox.SelectItems)</summary>
public class Review7SftpTests
{
    private static void RunSta(Action body)
    {
        Exception? error = null;
        var t = new Thread(() =>
        {
            try { body(); }
            catch (Exception ex) { error = ex; }
            finally { System.Windows.Threading.Dispatcher.CurrentDispatcher.InvokeShutdown(); }
        });
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
        t.Join();
        if (error != null) throw new Xunit.Sdk.XunitException(error.ToString());
    }

    [Fact]
    public void 수만_개_선택을_한_번에_복원한다()
    {
        RunSta(() =>
        {
            var items = Enumerable.Range(0, 30000)
                .Select(i => new SftpItem { Name = $"f{i:00000}", FullName = $"/d/f{i:00000}" }).ToList();
            var list = new SftpListBox { SelectionMode = System.Windows.Controls.SelectionMode.Extended, ItemsSource = items };
            var changed = 0;
            list.SelectionChanged += (_, _) => changed++;

            Assert.True(list.SelectItems(items.Where((_, i) => i % 2 == 0).ToList()));

            Assert.Equal(15000, list.SelectedItems.Count);
            // 한꺼번에 바꾸는지는 이벤트 횟수로 지킨다 (항목마다 바꾸면 수만 번) — 벽시계 한도는 부하 때 불안정해 두지 않는다
            Assert.Equal(1, changed);
        });
    }

    [Fact]
    public void 빈_목록을_주면_선택을_모두_해제한다()
    {
        RunSta(() =>
        {
            var items = Enumerable.Range(0, 10).Select(i => new SftpItem { Name = $"f{i}", FullName = $"/d/f{i}" }).ToList();
            var list = new SftpListBox { SelectionMode = System.Windows.Controls.SelectionMode.Extended, ItemsSource = items };
            list.SelectItems(items.Take(3).ToList());
            Assert.Equal(3, list.SelectedItems.Count);
            list.SelectItems(new List<SftpItem>());
            Assert.Empty(list.SelectedItems);
        });
    }
}
