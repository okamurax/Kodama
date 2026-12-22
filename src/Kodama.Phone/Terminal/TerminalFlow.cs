// Tsuzuri（同じ持ち主のアプリ。MIT）の TerminalFlow.cs を写したもの（2026-12-21）。KodamaPhone のターミナルのタブで使う。
// 直すときは、Tsuzuri 側の直しも見て、合わせるかを考える。
#nullable disable
using System;

namespace Kodama.Phone.Terminal
{
    /// <summary>
    /// 端末（xterm.js）に渡す出力の流れの制御（2026-12-15。利用者の希望: VS Code の端末と同じ安定感に）。
    /// 端末のページは、渡された出力を描き終えた字の数を知らせてくる（ack）。まだ描き終えていない字（渡した − 知らせの来た分）が上限に届いたら渡すのをやめ、
    /// 下限まで減ったらまた渡す。渡すのをやめている間は、出力が手前にたまり、たまりすぎると中のプログラムが書き込みで待つ（本物の端末と同じ）。
    /// 前は、ページが描き終えたかを見ずに渡し続けていて、出力が多いと、ページの中に描いていない出力がたまり続けた（描画が遅れる・止めてもしばらく流れ続ける）。
    /// 上限と下限は VS Code の端末と同じ（100,000 字・5,000 字）。画面と WebView2 に頼らないので、tools/terminal-text で確かめる。
    /// </summary>
    internal sealed class TerminalFlow
    {
        /// <summary>まだ描き終えていない字がこれに届いたら、渡すのをやめる。</summary>
        public const int High = 100000;

        /// <summary>ここまで減ったら、また渡す。</summary>
        public const int Low = 5000;

        private long _unacked;
        private bool _holding;

        /// <summary>渡すのをやめている。</summary>
        public bool Holding
        {
            get { return _holding; }
        }

        /// <summary>渡したが、描き終えたと知らせの来ていない字の数。</summary>
        public long Unacked
        {
            get { return _unacked; }
        }

        /// <summary>
        /// 今渡してよい字の数。limited が false なら、制御しない（いくらでも。見えていない端末は、ページの動きが遅くされるので、中のプログラムを待たせない）。
        /// 渡すのをやめている間は 0。そうでなければ、上限までの残り（1 字は必ず渡せる）。
        /// </summary>
        public int Room(bool limited)
        {
            if (!limited) return int.MaxValue;
            if (_holding) return 0;
            return (int)Math.Max(1, High - _unacked);
        }

        /// <summary>渡した。上限に届いたら、渡すのをやめる。</summary>
        public void Posted(int chars)
        {
            if (chars <= 0) return;
            _unacked += chars;
            if (_unacked >= High) _holding = true;
        }

        /// <summary>描き終えたと知らせが来た。渡すのをやめていて、下限まで減ったら true（また渡してよい）。知らせの数が渡した数より多くても、0 より下にはしない。</summary>
        public bool Acked(int chars)
        {
            if (chars <= 0) return false;
            _unacked = Math.Max(0, _unacked - chars);
            if (!_holding || _unacked > Low) return false;
            _holding = false;
            return true;
        }

        /// <summary>
        /// 見えていない端末に、ためた出力を渡すまでの待ち（ミリ秒。2026-12-19）。前に渡してから batchMs 経っていれば 0（すぐ渡す）、
        /// そうでなければ残りの時間（1 以上）。batchMs が 0 以下ならまとめない（いつも 0）。前に渡してからの時間が負（時計の都合）なら、残りを batchMs までにする。
        /// </summary>
        public static int HiddenWait(long sinceFlushMs, int batchMs)
        {
            if (batchMs <= 0 || sinceFlushMs >= batchMs) return 0;
            return (int)Math.Min(batchMs, batchMs - Math.Max(0, sinceFlushMs));
        }

        /// <summary>
        /// 数え直す（ページを読み直した・知らせが長く来ない）。ページの中の描いていない出力は無くなったか、数が合わなくなっているので、0 から数える。
        /// 渡すのをやめていたら true（また渡してよい）。
        /// </summary>
        public bool Reset()
        {
            var held = _holding;
            _unacked = 0;
            _holding = false;
            return held;
        }
    }
}
