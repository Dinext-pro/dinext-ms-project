"""Personal OAuth access for the Microsoft Project journal."""

import unittest
from uuid import uuid4

try:
    import frappe
    from frappe.tests.utils import FrappeTestCase
    from frappe.utils import add_to_date, now_datetime
    from werkzeug.test import EnvironBuilder
    from werkzeug.wrappers import Request
except ImportError:
    frappe = None
    FrappeTestCase = unittest.TestCase


@unittest.skipUnless(frappe is not None, "requires a Frappe test site")
class TestJournalOAuth(FrappeTestCase):
    def setUp(self):
        from dinext_msproject.api import journal_oauth

        self.auth = journal_oauth
        frappe.set_user("Administrator")
        self.auth.ensure_client()
        self.request = getattr(frappe.local, "request", None)
        self.form = frappe.local.form_dict
        self.addCleanup(self.restore_request)

    def restore_request(self):
        frappe.set_user("Administrator")
        frappe.local.request = self.request
        frappe.local.form_dict = self.form

    def call_from(self, path, authorization=None, method="GET", **args):
        headers = {"Authorization": authorization} if authorization else {}
        frappe.local.request = Request(EnvironBuilder(path=path, method=method, headers=headers).get_environ())
        frappe.local.form_dict = frappe._dict(args)

    def token(self, **fields):
        return frappe.get_doc({
            "doctype": "OAuth Bearer Token",
            "access_token": uuid4().hex,
            "client": self.auth.CLIENT_ID,
            "user": frappe.session.user,
            "scopes": self.auth.SCOPE,
            "expires_in": 600,
            "status": "Active",
            **fields,
        }).insert(ignore_permissions=True).name

    def test_idempotent_registration_and_public_parameters(self):
        self.auth.ensure_client()
        self.assertEqual(frappe.db.count("OAuth Client", {"name": self.auth.CLIENT_ID}), 1)
        frappe.set_user("Guest")
        self.assertEqual(self.auth.configuration(), {
            "clientId": self.auth.CLIENT_ID,
            "redirectUri": self.auth.CALLBACK_URI,
            "scope": self.auth.SCOPE,
        })

    def test_personal_bearer_opens_journal_and_checks_session(self):
        callback = "/api/method/dinext_msproject.api.journal_oauth.account"
        self.call_from(callback, "Bearer " + self.token())
        self.auth.limit_journal_bearer()
        self.assertEqual(self.auth.account(), {"siteId": frappe.local.site, "userId": "Administrator"})
        frappe.local.session.user = "Guest"
        self.assertEqual(self.auth.account(), {"code": "journal_oauth_required"})

    def test_expired_revoked_and_non_oauth_credentials_fail_even_with_a_login_cookie(self):
        callback = "/api/method/dinext_msproject.api.journal_oauth.account"
        expired = self.token(expiration_time=add_to_date(now_datetime(), seconds=-1))
        revoked = self.token(status="Revoked")
        unrelated_scope = self.token(scopes="mpp-export")
        for authorization in (None, "token synthetic:key", "Bearer " + expired, "Bearer " + revoked,
                              "Bearer " + unrelated_scope):
            with self.subTest(authorization_kind=authorization and authorization.split()[0]):
                self.call_from(callback, authorization)
                self.assertEqual(self.auth.account(), {"code": "journal_oauth_required"})
                self.assertEqual(frappe.response["http_status_code"], 401)

    def test_journal_grant_cannot_call_unrelated_apis_or_override_rpc_method(self):
        bearer = "Bearer " + self.token()
        self.call_from("/api/method/dinext_msproject.api.managed.plan_snapshot", bearer)
        self.auth.limit_journal_bearer()
        self.call_from("/api/method/dinext_msproject.api.assignment_capacity.daily_warning", bearer)
        self.auth.limit_journal_bearer()
        self.call_from("/api/resource/User", bearer)
        with self.assertRaises(frappe.PermissionError):
            self.auth.limit_journal_bearer()
        self.call_from("/api/method/dinext_msproject.api.managed.plan_snapshot", bearer,
                       cmd="frappe.auth.get_logged_user")
        with self.assertRaises(frappe.PermissionError):
            self.auth.limit_journal_bearer()

    def test_public_client_requires_s256_before_saving_an_authorization_code(self):
        options = {
            "doctype": "OAuth Authorization Code",
            "client": self.auth.CLIENT_ID,
            "user": frappe.session.user,
            "scopes": self.auth.SCOPE,
            "redirect_uri_bound_to_authorization_code": self.auth.CALLBACK_URI,
        }
        with self.assertRaises(frappe.ValidationError):
            frappe.get_doc({**options, "authorization_code": uuid4().hex}).insert(ignore_permissions=True)
        code = frappe.get_doc({
            **options, "authorization_code": uuid4().hex, "code_challenge": "z" * 43,
            "code_challenge_method": "s256",
        }).insert(ignore_permissions=True)
        self.assertTrue(frappe.db.exists(code.doctype, code.name))

    def test_refresh_atomically_revokes_the_previous_journal_grant(self):
        refresh = uuid4().hex
        issued = self.token(refresh_token=refresh)
        self.call_from("/api/method/frappe.integrations.oauth2.get_token", method="POST",
                       grant_type="refresh_token", refresh_token=refresh)
        replacement = self.token(refresh_token=uuid4().hex)

        self.assertEqual(frappe.db.get_value("OAuth Bearer Token", issued, "status"), "Revoked")
        self.assertEqual(frappe.db.get_value("OAuth Bearer Token", replacement, "status"), "Active")
        with self.assertRaises(frappe.AuthenticationError):
            self.token(refresh_token=uuid4().hex)

    def test_journal_refresh_cannot_move_to_another_oauth_client(self):
        browser = frappe.get_doc({
            "doctype": "OAuth Client", "app_name": "OAuth isolation test",
            "grant_type": "Authorization Code", "response_type": "Code", "scopes": "ms-project-journal",
            "default_redirect_uri": "https://example.test/callback",
        }).insert(ignore_permissions=True)
        refresh = uuid4().hex
        issued = self.token(refresh_token=refresh)
        self.call_from("/api/method/frappe.integrations.oauth2.get_token", method="POST",
                       grant_type="refresh_token", refresh_token=refresh)

        with self.assertRaises(frappe.AuthenticationError):
            self.token(client=browser.name, refresh_token=uuid4().hex)
        self.assertEqual(frappe.db.get_value("OAuth Bearer Token", issued, "status"), "Active")
