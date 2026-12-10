# GraphDemo 截圖 / 錄製

這些檔案由 `fui --graph-demo --capture <目錄>` 生成：餵真實按鍵與滑鼠事件進同一狀態機，渲染結果直接寫成文字與 ANSI 位元組流，不是手繪示意圖。

- `*.txt`：純文字畫面（不含 SGR），可直接 diff，也可貼進任何編輯器。
- `*.ansi`：同一畫面的真實輸出位元組（整幀），`cat` 後終端會顯示配色與縮圖。
- `graph-demo.cast`：asciinema v2 錄製，`asciinema play graph-demo.cast` 可回放平移／縮放／選中過程。

本次寫出：

- 01-lod-far（160x44，18413B）
- 02-lod-compact（160x44，16003B）
- 03-lod-near（160x44，15497B）
- 04-lod-detail（160x44，16615B）
- 05-drill-breadcrumb（160x44，13900B）
- 06-narrow-80x24（80x24，5663B）
- 07-narrow-overview（80x24，2941B）
- 08-degraded-ansi16（120x36，7439B）
- 09-degraded-nocolor（120x36，7204B）
- 10-list-view（140x40，8868B）
- 11-organization（140x40，11247B）
- graph-demo.cast（asciinema v2）
