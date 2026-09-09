import 'dart:convert';

import 'package:flutter/material.dart';
import 'package:http/http.dart' as http;
import 'package:hiyasu_frontend/app_config.dart';
import 'package:hiyasu_frontend/services/session_storage_service.dart';

/// 會報詳情 —「單據處理狀況」
///
/// 資料來自 CMSComp**.dbo.BillHandleLog（見 HiyasuAPI/SQL/CreateBillHandleLogTable.sql）。
/// 統計從建表那天開始累積，之前的日期會自動退回舊的 ShippingStatusLog（涵蓋範圍較小），
/// 回傳的 source 欄位會標明用了哪個來源。
///
/// 用法（放進會報詳情頁，取代原本寫死「當日沒有處理到的單據」那張卡）：
///
///   BillHandleSection(
///     date: reportDate,          // 會報日期，yyyyMMdd 或 yyyy-MM-dd
///     loginId: reporterLoginId,  // 該筆會報「回報人」的登入帳號，不是當前登入者
///   )
///
/// ⚠️ loginId 一定要傳被查詢的那個人，主管看別人的會報時若用當前登入者會查錯人。

const Color _kMain = Color(0xFF2EA7A0);

// =====================================================================
// Model
// =====================================================================

class BillHandleAction {
  final String code;
  final String name;
  final int count;

  BillHandleAction({required this.code, required this.name, required this.count});

  factory BillHandleAction.fromJson(Map<String, dynamic> j) => BillHandleAction(
        code: (j['Code'] ?? j['code'] ?? '').toString(),
        name: (j['Name'] ?? j['name'] ?? '').toString(),
        count: int.tryParse('${j['Count'] ?? j['count'] ?? 0}') ?? 0,
      );
}

class BillHandleItem {
  final String billNo;
  final String billTypeName;
  final String actionName;
  final String occurredAt;

  BillHandleItem({
    required this.billNo,
    required this.billTypeName,
    required this.actionName,
    required this.occurredAt,
  });

  factory BillHandleItem.fromJson(Map<String, dynamic> j) => BillHandleItem(
        billNo: (j['BillNo'] ?? j['billNo'] ?? '').toString(),
        billTypeName: (j['BillTypeName'] ?? j['billTypeName'] ?? '').toString(),
        actionName: (j['ActionName'] ?? j['actionName'] ?? '').toString(),
        occurredAt: (j['OccurredAt'] ?? j['occurredAt'] ?? '').toString(),
      );

  /// 「14:32 挑貨 銷貨訂單 250908-A001」
  String get displayLine {
    final t = occurredAt.length >= 16 ? occurredAt.substring(11, 16) : occurredAt;
    final parts = <String>[t, actionName, if (billTypeName.isNotEmpty) billTypeName, billNo]
        .where((x) => x.isNotEmpty)
        .toList();
    return parts.join('  ');
  }
}

class BillHandleDaily {
  final bool ok;
  final String msg;
  final String text;
  final int total;
  final String source;
  final List<BillHandleAction> actions;
  final List<BillHandleItem> bills;
  final List<String> excluded;

  BillHandleDaily({
    required this.ok,
    this.msg = '',
    this.text = '',
    this.total = 0,
    this.source = '',
    this.actions = const [],
    this.bills = const [],
    this.excluded = const [],
  });

  factory BillHandleDaily.fromJson(Map<String, dynamic> j) {
    List<T> list<T>(dynamic v, T Function(Map<String, dynamic>) f) {
      if (v is! List) return <T>[];
      return v.whereType<Map>().map((e) => f(Map<String, dynamic>.from(e))).toList();
    }

    return BillHandleDaily(
      ok: j['ok'] == true,
      msg: (j['msg'] ?? '').toString(),
      text: (j['text'] ?? '').toString(),
      total: int.tryParse('${j['total'] ?? 0}') ?? 0,
      source: (j['source'] ?? '').toString(),
      actions: list(j['actions'], BillHandleAction.fromJson),
      bills: list(j['bills'], BillHandleItem.fromJson),
      excluded: (j['excluded'] is List)
          ? (j['excluded'] as List).map((e) => e.toString()).toList()
          : const [],
    );
  }
}

// =====================================================================
// Service
// =====================================================================

class BillHandleService {
  /// 取某人某天的單據處理狀況。
  /// [loginId] 傳被查詢者的登入帳號；不傳則用當前登入者。
  static Future<BillHandleDaily> fetchDaily({
    required String date,
    String? loginId,
    String? comp,
  }) async {
    final token = SessionStorageService.get('hiyasu_token') ?? '';
    final c = comp ?? SessionStorageService.get('hiyasu_company') ?? '';
    final id = loginId ?? SessionStorageService.get('hiyasu_login_id') ?? '';

    if (id.isEmpty) {
      return BillHandleDaily(ok: false, msg: '缺少 loginId');
    }

    final headers = <String, String>{'Content-Type': 'application/json'};
    if (token.isNotEmpty) headers['Authorization'] = 'Bearer $token';

    final uri = Uri.parse(
      '${AppConfig.apiBaseUrl}/api/WorkReport_BillHandle/GetDailyText'
      '?comp=$c&loginId=${Uri.encodeQueryComponent(id)}'
      '&date=${Uri.encodeQueryComponent(date)}',
    );

    try {
      final resp = await http.get(uri, headers: headers).timeout(const Duration(seconds: 15));
      if (resp.statusCode != 200) {
        return BillHandleDaily(ok: false, msg: '服務回應異常 (${resp.statusCode})');
      }
      final j = jsonDecode(utf8.decode(resp.bodyBytes));
      if (j is! Map) return BillHandleDaily(ok: false, msg: '回應格式錯誤');
      return BillHandleDaily.fromJson(Map<String, dynamic>.from(j));
    } catch (_) {
      return BillHandleDaily(ok: false, msg: '讀取失敗，請稍後再試');
    }
  }
}

// =====================================================================
// Widget
// =====================================================================

class BillHandleSection extends StatefulWidget {
  /// 會報日期，yyyyMMdd 或 yyyy-MM-dd
  final String date;

  /// 被查詢者的登入帳號（會報的回報人）
  final String loginId;

  /// 公司別，不傳用當前登入的公司
  final String? comp;

  const BillHandleSection({
    Key? key,
    required this.date,
    required this.loginId,
    this.comp,
  }) : super(key: key);

  @override
  State<BillHandleSection> createState() => _BillHandleSectionState();
}

class _BillHandleSectionState extends State<BillHandleSection> {
  late Future<BillHandleDaily> _future;
  bool _expanded = false;

  @override
  void initState() {
    super.initState();
    _future = _load();
  }

  @override
  void didUpdateWidget(covariant BillHandleSection old) {
    super.didUpdateWidget(old);
    if (old.date != widget.date || old.loginId != widget.loginId || old.comp != widget.comp) {
      setState(() => _future = _load());
    }
  }

  Future<BillHandleDaily> _load() => BillHandleService.fetchDaily(
        date: widget.date,
        loginId: widget.loginId,
        comp: widget.comp,
      );

  @override
  Widget build(BuildContext context) {
    return _card(
      child: FutureBuilder<BillHandleDaily>(
        future: _future,
        builder: (context, snap) {
          if (snap.connectionState != ConnectionState.done) {
            return const Padding(
              padding: EdgeInsets.symmetric(vertical: 4),
              child: SizedBox(
                height: 18,
                width: 18,
                child: CircularProgressIndicator(strokeWidth: 2, color: _kMain),
              ),
            );
          }

          final d = snap.data;
          if (d == null || !d.ok) {
            return Text(
              d?.msg.isNotEmpty == true ? d!.msg : '讀取失敗',
              style: const TextStyle(fontSize: 15, color: Colors.grey),
            );
          }

          if (d.total == 0) {
            return const Text(
              '當日沒有處理到的單據',
              style: TextStyle(fontSize: 15, color: Colors.grey),
            );
          }

          return Column(
            crossAxisAlignment: CrossAxisAlignment.start,
            children: [
              Text(d.text, style: const TextStyle(fontSize: 15, color: Colors.black87)),
              const SizedBox(height: 8),
              InkWell(
                onTap: () => setState(() => _expanded = !_expanded),
                child: Padding(
                  padding: const EdgeInsets.symmetric(vertical: 4),
                  child: Row(
                    children: [
                      Text(
                        _expanded ? '收合明細' : '查看明細',
                        style: const TextStyle(fontSize: 14, color: _kMain, fontWeight: FontWeight.w600),
                      ),
                      Icon(
                        _expanded ? Icons.keyboard_arrow_up : Icons.keyboard_arrow_down,
                        size: 20,
                        color: _kMain,
                      ),
                    ],
                  ),
                ),
              ),
              if (_expanded) ...[
                const Divider(height: 12),
                ...d.bills.map(
                  (b) => Padding(
                    padding: const EdgeInsets.symmetric(vertical: 3),
                    child: Text(
                      b.displayLine,
                      style: const TextStyle(fontSize: 14, color: Colors.black87),
                    ),
                  ),
                ),
                if (d.excluded.isNotEmpty) ...[
                  const SizedBox(height: 8),
                  ...d.excluded.map(
                    (e) => Padding(
                      padding: const EdgeInsets.only(top: 2),
                      child: Text(
                        '※ $e',
                        style: const TextStyle(fontSize: 12, color: Colors.grey),
                      ),
                    ),
                  ),
                ],
              ],
            ],
          );
        },
      ),
    );
  }

  Widget _card({required Widget child}) {
    return Container(
      width: double.infinity,
      padding: const EdgeInsets.all(16),
      decoration: BoxDecoration(
        color: Colors.white,
        borderRadius: BorderRadius.circular(14),
        boxShadow: [
          BoxShadow(color: Colors.black.withOpacity(0.06), blurRadius: 8, offset: const Offset(0, 3)),
        ],
      ),
      child: Column(
        crossAxisAlignment: CrossAxisAlignment.start,
        children: [
          const Text(
            '單據處理狀況',
            style: TextStyle(fontSize: 17, fontWeight: FontWeight.w700, color: _kMain),
          ),
          const SizedBox(height: 10),
          child,
        ],
      ),
    );
  }
}
